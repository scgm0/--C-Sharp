@tool
extends RefCounted

## Minimal HTTP/1.1 loop for the editor bridge: one request per connection,
## `Connection: close`, UTF-8 JSON bodies, no TLS, no keep-alive.
##
## The security decisions live in [method _guard] and every byte on the wire comes out of
## [method _response_bytes], so both can be exercised without a socket. The server emits no CORS
## headers at all: the supported clients are local agents and CLI tools, and the unconditional
## `Access-Control-Allow-Origin: *` of the previous version is what made this API drivable from
## any web page the user happened to have open (finding B1).

const BIND_HOST := "127.0.0.1"
const MAX_REQUEST_BYTES := 1024 * 1024
const MAX_CLIENTS := 8
## How many connections beyond `max_clients` may exist only to carry a 503 and drain the peer's
## request bytes (see [method poll]). Everything past `max_clients + REJECT_DRAIN_SLACK` is refused
## and closed at once, so an accept flood still cannot grow the client list without bound.
const REJECT_DRAIN_SLACK := 8
const CLIENT_TIMEOUT_SEC := 15.0

## How long an answered connection is kept in the `draining` state before it is closed, so that
## the response can leave the kernel send buffer and the peer's remaining request bytes can be
## drained (see [method _drain_inbound]).
const DRAIN_TIMEOUT_SEC := 0.5
## Upper bound of bytes dropped per drain tick, so that a peer cannot force a large allocation.
const DRAIN_READ_MAX := 65536

const CR := 13 # '\r'
const LF := 10 # '\n'
const PERCENT := 37 # '%'

# Public policy, assigned by plugin.gd from config.gd.
var auth_token: String = ""
var auth_header: String = "X-GDEditorBridge-Token"
var allowed_hosts: PackedStringArray = PackedStringArray(["127.0.0.1", "localhost"])
var allowed_origins: PackedStringArray = PackedStringArray()
var max_clients: int = MAX_CLIENTS
var client_timeout_sec: float = CLIENT_TIMEOUT_SEC

var _tcp: TCPServer
var _clients: Array = []
var _routes
## Address the listener was bound to. Carried into the parsed request for diagnostics only: the
## guard authorises a request against its own `Host` header, never against this value.
var _listen_host: String = BIND_HOST


func setup(routes) -> void:
	_routes = routes


func listen(port: int, host: String = "127.0.0.1") -> Error:
	stop()
	_listen_host = host if not host.is_empty() else BIND_HOST
	_tcp = TCPServer.new()
	var err := _tcp.listen(port, _listen_host)
	if err != OK:
		_tcp = null
	return err


func stop() -> void:
	for client in _clients:
		_close_peer(client.get("peer"))
	_clients.clear()
	if _tcp:
		_tcp.stop()
		_tcp = null


func poll() -> void:
	if _tcp == null:
		return
	var limit := maxi(int(max_clients), 1)
	var ceiling := limit + REJECT_DRAIN_SLACK
	while _tcp.is_connection_available():
		var peer: StreamPeerTCP = _tcp.take_connection()
		if peer == null:
			break
		peer.set_no_delay(true)
		if _clients.size() >= ceiling:
			# Hard ceiling: the rejections below are kept in `_clients` to drain, so the list has to
			# stop growing somewhere. Past `max_clients + REJECT_DRAIN_SLACK` the connection is refused
			# and closed in the same tick - the only answer that can still be lost to a reset, and it
			# only happens under a flood.
			var refused := _new_client(peer)
			_send_response(refused, _busy_response())
			_drain_inbound(peer)
			_close_peer(peer)
			continue
		var client := _new_client(peer)
		if _clients.size() >= limit:
			# M4: never stall a client because the slots are taken - accept it, answer 503 with
			# Retry-After, and keep it draining like every other answer. Closing the socket in the same
			# tick as the write let the kernel answer the client's still-arriving request bytes with an
			# RST, which destroyed the 503 that was already on the wire.
			_send_response(client, _busy_response())
		_clients.append(client)
	var still_open: Array = []
	for client in _clients:
		if _poll_client(client):
			still_open.append(client)
	_clients = still_open


## State of one connection. `handled` and `responded` are the replay guards of finding M1: a
## request is dispatched exactly once, and a connection is answered exactly once.
func _new_client(peer: StreamPeerTCP) -> Dictionary:
	var now := Time.get_ticks_usec()
	return {
		"peer": peer,
		"buffer": PackedByteArray(),
		"started_usec": now,
		"last_activity_usec": now,
		"parse_len": -1,
		"parse": null,
		"handled": false,
		"responded": false,
		"draining": false,
		"drain_deadline_usec": 0,
	}


## Returns true while the server still owns the connection.
func _poll_client(client: Dictionary) -> bool:
	var peer: StreamPeerTCP = client.get("peer")
	if peer == null:
		return false
	peer.poll()
	var status := peer.get_status()
	if status == StreamPeerTCP.STATUS_NONE or status == StreamPeerTCP.STATUS_ERROR:
		_close_peer(peer)
		return false
	if bool(client.get("draining", false)):
		# M2: the response is already in the kernel send buffer, so there is nothing left to write.
		# Waiting one more tick instead of disconnecting right after put_data lets the peer's bytes
		# arrive without an RST, and lets us notice the peer closing first.
		_drain_inbound(peer)
		if Time.get_ticks_usec() >= int(client.get("drain_deadline_usec", 0)):
			_close_peer(peer)
			return false
		return true
	if bool(client.get("handled", false)) and not bool(client.get("responded", false)):
		# M1: the request was dispatched but no response was produced - a route handler raised a
		# runtime error, which GDScript cannot catch and which aborts the caller. Answer once here;
		# the request is never dispatched again because `handled` was already set.
		return _answer(client, _error_response(500, "Request handler failed"))
	var now := Time.get_ticks_usec()
	var buffer: PackedByteArray = client.get("buffer", PackedByteArray())
	if (now - int(client.get("last_activity_usec", now))) / 1000000.0 > float(client_timeout_sec):
		# M4: idle timeout, measured from the last received byte instead of from connect time.
		if buffer.is_empty():
			# A connection that never sent a single byte is not an incomplete request.
			_close_peer(peer)
			return false
		return _answer(client, _error_response(408, "Request timed out"))
	var available := peer.get_available_bytes()
	if available > 0:
		var received: Array = peer.get_partial_data(available)
		if received[0] != OK:
			_close_peer(peer)
			return false
		var chunk: PackedByteArray = received[1]
		if buffer.size() + chunk.size() > MAX_REQUEST_BYTES:
			return _answer(client, _error_response(413, "Request too large"))
		buffer.append_array(chunk)
		client["buffer"] = buffer
		client["last_activity_usec"] = now
	# The parse result is cached and only recomputed when the byte count changed, i.e. when new
	# bytes actually arrived; nothing else ever mutates the buffer.
	if int(client.get("parse_len", -1)) != buffer.size():
		client["parse"] = _try_parse_request(buffer, _listen_host)
		client["parse_len"] = buffer.size()
	var parsed: Variant = client.get("parse")
	if parsed == null:
		# Incomplete request: keep reading, the idle timeout bounds the wait.
		return true
	var request: Dictionary = parsed
	if request.has("error"):
		return _answer(client, _error_response(int(request.get("status", 400)), str(request["error"])))
	var rejection: Variant = _guard(request)
	if rejection != null:
		return _answer(client, rejection)
	# Mark before dispatching: even a handler that aborts the script must never run twice.
	client["handled"] = true
	if _routes == null:
		return _answer(client, _error_response(500, "Server is not configured"))
	var response: Variant = _routes.handle_request(request)
	if response is Dictionary:
		var handled: Dictionary = response
		return _answer(client, handled)
	# M1: a handler must never leave a client half-handled.
	return _answer(client, _error_response(500, "Request handler returned an invalid response"))


## Answer one connection and keep it draining until the next poll tick closes it.
func _answer(client: Dictionary, response: Dictionary) -> bool:
	_send_response(client, response)
	return true


## The answer for a client that cannot get a slot (M4). One definition, so the drain path and the
## hard-ceiling path can never drift apart.
func _busy_response() -> Dictionary:
	return _error_response(503, "Server is busy", { "Retry-After": "1" })


## Parse one complete request out of `buffer`.
##
## Returns null while the request is incomplete (keep reading), a Dictionary carrying an "error"
## string plus the "status" to answer with when it is malformed, or the request dictionary
## {method, path, query, headers, body, body_size, version, local_host}.
##
## Offsets here are BYTE offsets. The header terminator is located on the PackedByteArray itself:
## finding "\r\n\r\n" in a decoded String returns a *character* index, which differs from the byte
## offset as soon as a header contains a non-ASCII byte, and the body was then sliced at the wrong
## place. Only the header region is ever decoded to a String.
##
## `host` is the address the listener was bound to; it is recorded as `local_host` for diagnostics.
## The guard never trusts it - a request is authorised against its own Host header.
func _try_parse_request(buffer: PackedByteArray, host: String) -> Variant:
	if buffer.is_empty():
		return null
	var terminator := _find_header_end(buffer)
	var header_end: int = terminator[0]
	if header_end < 0:
		return null
	var sep_len: int = terminator[1]
	var lines := buffer.slice(0, header_end).get_string_from_utf8().split("\n")
	var request_line := lines[0].strip_edges().trim_suffix("\r")
	if request_line.is_empty():
		# Explicit check: String.split() never returns an empty array, so the old "Empty request"
		# branch could never run and an empty request line fell through to other errors.
		return _parse_error(400, "Empty request line")
	var parts := request_line.split(" ")
	if parts.size() != 3:
		# The historical 2-part case ("GET /") keeps its exact message; 4+ parts (a space in the
		# target, a mangled request line) are equally malformed.
		return _parse_error(400, "Malformed request line")
	var version := parts[2]
	if version != "HTTP/1.0" and version != "HTTP/1.1":
		return _parse_error(400, "Unsupported HTTP version: %s" % version)
	var method := parts[0].to_upper()
	var raw_target := parts[1]
	if raw_target.begins_with("http://") or raw_target.begins_with("https://"):
		# absolute-form target: keep the path, drop the authority (the Host header is the only host
		# the guard trusts, so no authority information is lost).
		var authority_start := raw_target.find("://") + 3
		var slash := raw_target.find("/", authority_start)
		raw_target = "/" if slash < 0 else raw_target.substr(slash)
	var headers := {}
	for i in range(1, lines.size()):
		var line := lines[i].strip_edges().trim_suffix("\r")
		if line.is_empty():
			continue
		var colon := line.find(":")
		if colon <= 0:
			continue
		var key := line.substr(0, colon).strip_edges().to_lower()
		var value := line.substr(colon + 1).strip_edges()
		if key.is_empty():
			continue
		if key == "content-length" and (headers.has(key) or value.contains(",")):
			# Two Content-Length values (two headers or a list) are a request-smuggling shape;
			# refuse the request instead of letting one of them win silently.
			return _parse_error(400, "Duplicate Content-Length header")
		headers[key] = value
	# M3: framing is validated before anything else is decided about the body.
	var transfer_encoding := str(headers.get("transfer-encoding", "")).strip_edges().to_lower()
	if not transfer_encoding.is_empty() and headers.has("content-length"):
		return _parse_error(400, "Transfer-Encoding must not be combined with Content-Length")
	if transfer_encoding.contains("chunked"):
		# Never treat a chunked body as empty: the handler would run with no input at all while
		# still answering 200. This server does not decode chunked bodies.
		return _parse_error(400, "Chunked transfer encoding is not supported")
	if not transfer_encoding.is_empty():
		return _parse_error(400, "Unsupported Transfer-Encoding: %s" % transfer_encoding)
	var body_length := 0
	if headers.has("content-length"):
		var raw_length := str(headers["content-length"]).strip_edges()
		if not raw_length.is_valid_int():
			return _parse_error(400, "Invalid Content-Length header")
		body_length = int(raw_length)
		if body_length < 0:
			return _parse_error(400, "Invalid Content-Length header")
		if body_length > MAX_REQUEST_BYTES:
			# Reject on the header, before the body is transferred.
			return _parse_error(413, "Request body is larger than %d bytes" % MAX_REQUEST_BYTES)
	var path := raw_target
	var query_string := ""
	var qpos := raw_target.find("?")
	if qpos >= 0:
		path = raw_target.substr(0, qpos)
		query_string = raw_target.substr(qpos + 1)
	path = _normalize_path(_percent_decode(path))
	if _has_dotdot_segment(path):
		# Checked after decoding: "%2e%2e" is the same traversal attempt as "..".
		return _parse_error(400, "Path traversal is not allowed")
	var body_start := header_end + sep_len
	var body_bytes := PackedByteArray()
	if headers.has("content-length"):
		if buffer.size() - body_start < body_length:
			# The body is still in flight.
			return null
		body_bytes = buffer.slice(body_start, body_start + body_length)
	elif method == "POST" or method == "PUT":
		# Without a framing header the end of the body is unknowable, and guessing "empty" made
		# POST /v1/execute-script run with no source. Tell the client instead (411).
		return _parse_error(411, "Content-Length is required for %s requests" % method)
	return {
		"method": method,
		"path": path,
		"query": _parse_query(query_string),
		"headers": headers,
		"body": body_bytes.get_string_from_utf8(),
		"body_size": body_bytes.size(),
		"version": version,
		"local_host": host,
	}


## Byte-level search for the end of the header block: [index, separator_length], or [-1, 0].
## Uses the integer form of PackedByteArray.find (the byte 10) and never decodes to a String.
func _find_header_end(buffer: PackedByteArray) -> Array:
	var i := buffer.find(LF)
	while i >= 0:
		if i >= 3 and buffer[i - 1] == CR and buffer[i - 2] == LF and buffer[i - 3] == CR:
			return [i - 3, 4]
		if i >= 1 and buffer[i - 1] == LF:
			return [i - 1, 2]
		i = buffer.find(LF, i + 1)
	return [-1, 0]


## Malformed request: the caller answers `status` without dispatching anything.
func _parse_error(status: int, message: String) -> Dictionary:
	return { "error": message, "status": status }


func _normalize_path(path: String) -> String:
	if path.is_empty():
		return "/"
	if path != "/" and path.ends_with("/"):
		return path.substr(0, path.length() - 1)
	return path


func _has_dotdot_segment(path: String) -> bool:
	for segment in path.split("/"):
		if segment == "..":
			return true
	return false


func _parse_query(query_string: String) -> Dictionary:
	var result := {}
	if query_string.is_empty():
		return result
	for pair in query_string.split("&"):
		if pair.is_empty():
			continue
		var eq := pair.find("=")
		var key := pair
		var value := ""
		if eq >= 0:
			key = pair.substr(0, eq)
			value = pair.substr(eq + 1)
		result[_decode_query_component(key)] = _decode_query_component(value)
	return result


## "+" means a space in a query component only (application/x-www-form-urlencoded); the path is
## never decoded this way, so a literal "+" in a path stays a "+".
func _decode_query_component(text: String) -> String:
	if text.contains("+"):
		text = text.replace("+", " ")
	return _percent_decode(text)


## Percent-decoding for the path and for the query components (which differ only in the "+" rule
## above): "%XX" is decoded for UPPER- and lower-case hex, a literal "+" is left alone, and a
## malformed escape ("%zz", a trailing "%", a truncated "%2") stays literal text.
##
## String.uri_decode() must not be used here. It is the renamed http_unescape() of Godot 3 (see the
## 3-to-4 rename map) and on 4.7.1 it turns every "+" into a space while accepting upper-case hex
## digits only, so uri_decode("%2e") is "2e" - the "%" is dropped. Decoding the path with it made a
## literal "+" a space and let GET /%2e%2e/ through the traversal check as the literal "/2e2e/".
func _percent_decode(text: String) -> String:
	if not text.contains("%"):
		return text
	var source := text.to_utf8_buffer()
	var decoded := PackedByteArray()
	var index := 0
	while index < source.size():
		if source[index] == PERCENT and index + 2 < source.size():
			var high := _hex_digit(source[index + 1])
			var low := _hex_digit(source[index + 2])
			if high >= 0 and low >= 0:
				decoded.append(high * 16 + low)
				index += 3
				continue
		decoded.append(source[index])
		index += 1
	return decoded.get_string_from_utf8()


## Value of one ASCII hex digit, or -1 when the byte is not a hex digit.
func _hex_digit(value: int) -> int:
	if value >= 48 and value <= 57: # 0-9
		return value - 48
	if value >= 97 and value <= 102: # a-f
		return value - 87
	if value >= 65 and value <= 70: # A-F
		return value - 55
	return -1


## The security layer (B1). Returns null when the request may proceed, otherwise the response to
## answer it with (403/401/415).
##
## The order is deliberate: the Host check runs first, so a DNS-rebinding page learns nothing - not
## even whether a token is required - before it is rejected; Origin follows because only browsers
## send it; the token is checked after that, and the content-type check comes last because it only
## guards the body and must never be able to mask an authentication failure.
func _guard(request: Dictionary) -> Variant:
	var headers: Dictionary = request.get("headers", {})
	var host_header := str(headers.get("host", "")).strip_edges()
	if host_header.is_empty():
		return _error_response(403, "Missing Host header")
	if not _host_allowed(_host_without_port(host_header)):
		return _error_response(403, "Host is not allowed: %s" % host_header)
	# CLI clients send no Origin header at all, so an empty allowed_origins rejects exactly the
	# cross-origin browser requests and leaves every other client working.
	var origin := str(headers.get("origin", "")).strip_edges()
	if not origin.is_empty() and not _origin_allowed(origin):
		return _error_response(403, "Origin is not allowed: %s" % origin)
	var path := str(request.get("path", "/"))
	if not auth_token.is_empty() and path != "/" and path != "/health":
		# "/" and "/health" are exempt as exact matches, so a client can discover the port and the
		# auth scheme; every other path needs the token.
		var presented := _presented_tokens(headers)
		if presented.is_empty():
			return _error_response(401, "Missing authentication token")
		if not presented.has(auth_token):
			return _error_response(403, "Invalid authentication token")
	if _request_has_body(request):
		var base := str(headers.get("content-type", "")).split(";")[0].strip_edges().to_lower()
		if not base.is_empty() and base != "application/json":
			# Only a *declared* wrong type is refused: curl sends no content type at all.
			return _error_response(415, "Unsupported content type: %s" % base)
	return null


## `Host` value with the port (and IPv6 brackets) removed, lower-cased for comparison.
func _host_without_port(host_header: String) -> String:
	var host := host_header.strip_edges()
	if host.begins_with("["):
		var end := host.find("]")
		if end > 0:
			return host.substr(1, end - 1).to_lower()
		return host.to_lower()
	var colon := host.find(":")
	if colon >= 0:
		host = host.substr(0, colon)
	return host.to_lower()


func _host_allowed(host_name: String) -> bool:
	for allowed in allowed_hosts:
		# The port is stripped from the configured entries too, so "localhost:17871" in the
		# project settings still matches.
		if _host_without_port(str(allowed)) == host_name:
			return true
	return false


func _origin_allowed(origin: String) -> bool:
	var candidate := origin.strip_edges().to_lower()
	for allowed in allowed_origins:
		if str(allowed).strip_edges().to_lower() == candidate:
			return true
	return false


## Tokens the client presented, in both accepted forms; empty when it presented none.
func _presented_tokens(headers: Dictionary) -> PackedStringArray:
	var tokens := PackedStringArray()
	var name := auth_header.strip_edges().to_lower()
	if not name.is_empty() and headers.has(name):
		var direct := str(headers[name]).strip_edges()
		if not direct.is_empty():
			tokens.append(direct)
	var authorization := str(headers.get("authorization", "")).strip_edges()
	if authorization.length() > 7 and authorization.substr(0, 7).to_lower() == "bearer ":
		var bearer := authorization.substr(7).strip_edges()
		if not bearer.is_empty():
			tokens.append(bearer)
	return tokens


func _request_has_body(request: Dictionary) -> bool:
	if request.has("body_size"):
		return int(request["body_size"]) > 0
	return not str(request.get("body", "")).is_empty()


## Wire bytes of a response: status line, headers, body. Pure; used by [method _write_response]
## and by tests. `response` is the routes.gd shape
## {status:int, content_type:String, json:Dictionary} or {..., body_bytes:PackedByteArray},
## optionally with an extra `headers:Dictionary` (used for Retry-After on 503).
func _response_bytes(response: Dictionary) -> PackedByteArray:
	var status := int(response.get("status", 200))
	if status < 100 or status > 599:
		status = 500
	var content_type := _sanitize_header_value(str(response.get("content_type", "application/json; charset=utf-8")))
	if content_type.is_empty():
		content_type = "application/octet-stream"
	var body := _response_body(response)
	# No CORS headers at all (B1): they only widened the reach of the API, and no supported client
	# is a web page. The OPTIONS 204 from routes.gd therefore carries none either.
	var head := "HTTP/1.1 %d %s\r\n" % [status, _status_reason(status)]
	head += "Content-Type: %s\r\n" % content_type
	head += "Content-Length: %d\r\n" % body.size()
	head += "Connection: close\r\n"
	var extra: Variant = response.get("headers")
	if extra is Dictionary:
		var extra_headers: Dictionary = extra
		for key in extra_headers:
			var name := str(key).strip_edges()
			var value := _sanitize_header_value(str(extra_headers[key]))
			if name.is_empty() or value.is_empty():
				continue
			if name.contains(":") or name.contains(" ") or name.contains("\r") or name.contains("\n"):
				# Never let a caller inject a header or a second response.
				continue
			head += "%s: %s\r\n" % [name, value]
	head += "\r\n"
	var bytes := head.to_utf8_buffer()
	bytes.append_array(body)
	return bytes


func _response_body(response: Dictionary) -> PackedByteArray:
	if response.has("body_bytes"):
		var bytes: Variant = response["body_bytes"]
		if bytes is PackedByteArray:
			return bytes
		return PackedByteArray()
	if response.has("json"):
		return JSON.stringify(response["json"]).to_utf8_buffer()
	return PackedByteArray()


## Write a response to a peer. True only when every byte was accepted by the socket.
##
## What this relies on in Godot 4.7.1 (`core/io/stream_peer_socket.cpp`): `put_data()` is a
## *blocking* write - `StreamPeerSocket::write(..., p_block = true)` loops and calls
## `_sock->poll(POLL_TYPE_OUT, -1)` whenever the kernel send buffer is full - and it returns OK
## only after the last byte has been handed to the kernel; on a hard error it closes the socket
## itself and returns FAILED. There is no script-visible way to observe "everything was
## delivered": `StreamPeerSocket::wait()` is not bound to GDScript, and `get_available_bytes()` is
## the *inbound* queue. So the response goes out as a single put_data call (the old code issued two
## - header then body - and discarded both results), and the caller keeps the peer in the
## `draining` state for a poll tick instead of disconnecting immediately (M2).
## The close that follows is a graceful FIN because no SO_LINGER is set anywhere in the engine.
func _write_response(peer: StreamPeer, response: Dictionary) -> bool:
	if peer == null:
		return false
	return peer.put_data(_response_bytes(response)) == OK


## Answer one connection at most once. Returns true when the response is on its way.
func _send_response(client: Dictionary, response: Dictionary) -> bool:
	if bool(client.get("responded", false)):
		# M1: never answer the same connection twice.
		return false
	var peer: StreamPeerTCP = client.get("peer")
	client["handled"] = true
	client["responded"] = true
	if peer == null:
		return false
	if not _write_response(peer, response):
		# put_data failed: StreamPeerSocket::write already closed the socket, so the response is
		# lost and there is nothing left to drain.
		_close_peer(peer)
		return false
	client["draining"] = true
	client["drain_deadline_usec"] = Time.get_ticks_usec() + int(DRAIN_TIMEOUT_SEC * 1000000.0)
	return true


func _close_peer(peer: StreamPeerTCP) -> void:
	if peer == null:
		return
	peer.disconnect_from_host()


## Read and discard whatever the peer sent. This runs for connections we already answered or
## rejected: closing a socket whose receive buffer still holds data makes the OS send an RST, which
## can destroy a response that is still on the wire.
func _drain_inbound(peer: StreamPeerTCP) -> void:
	if peer == null:
		return
	var available := peer.get_available_bytes()
	if available <= 0:
		return
	peer.get_partial_data(mini(available, DRAIN_READ_MAX))


func _error_response(status: int, message: String, headers: Dictionary = {}) -> Dictionary:
	var response := {
		"status": status,
		"content_type": "application/json; charset=utf-8",
		"json": { "ok": false, "error": message },
	}
	if not headers.is_empty():
		response["headers"] = headers
	return response


## Response header values are emitted verbatim, so CR/LF are folded away first.
func _sanitize_header_value(value: String) -> String:
	return value.replace("\r", " ").replace("\n", " ").strip_edges()


func _status_reason(status: int) -> String:
	match status:
		200:
			return "OK"
		204:
			return "No Content"
		400:
			return "Bad Request"
		401:
			return "Unauthorized"
		403:
			return "Forbidden"
		404:
			return "Not Found"
		405:
			return "Method Not Allowed"
		408:
			return "Request Timeout"
		409:
			return "Conflict"
		411:
			return "Length Required"
		413:
			return "Payload Too Large"
		415:
			return "Unsupported Media Type"
		429:
			return "Too Many Requests"
		500:
			return "Internal Server Error"
		503:
			return "Service Unavailable"
		_:
			return "Error"
