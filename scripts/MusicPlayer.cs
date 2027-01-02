using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using HttpClient = System.Net.Http.HttpClient;

#nullable enable

namespace 球武道.scripts;

/// <summary>
/// 在线音乐播放器（autoload）：
/// 从网易云音乐歌单拉取鸣潮相关曲目，按需下载 MP3 到用户目录缓存并随机循环播放。
/// 用 AudioStreamPlayer 播放，--write-movie 录制时声音会自动进入电影音轨，无需后期再加 BGM。
/// 快捷键：F7 播放/暂停，F8 下一首，F9 切换音量，F10 静音。
/// 曲名自动跑马灯滚动（短曲名也滚动）；可配置项（歌单 ID、音量、时长过滤、缓存上限、HUD 位置与字号、
/// 跑马灯速度）均通过 `[Export]` 属性写入 scenes/MusicPlayer.tscn，可在编辑器中直接修改。
/// </summary>
public partial class MusicPlayer : Node {
	private const string UserAgent = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36";
	private const string MusicReferer = "https://music.163.com/";
	private const int DetailBatchSize = 100;
	private const int MaxDetailConcurrency = 4;
	private const long CacheFreshSeconds = 7 * 86400;
	private const int PrefetchMinBytes = 32768;
	private static readonly float[] VolumeStepsDb = [-12f, -8f, -4f, 0f];

	private static readonly HttpClient Http = CreateHttpClient();

	// ---- 可在场景文件（scenes/MusicPlayer.tscn）中直接修改的配置 ----

	/// <summary>网易云音乐歌单 ID（默认 9110196326：《鸣潮》原声集）。</summary>
	[ExportGroup("在线歌单")]
	[Export(PropertyHint.None, "")]
	public long PlaylistId { get; set; } = 9110196326;

	/// <summary>是否启用音乐模块。</summary>
	[Export]
	public bool Enabled { get; set; } = true;

	/// <summary>默认播放音量（dB；0 为原始音量）。</summary>
	[ExportGroup("音频")]
	[Export(PropertyHint.Range, "-40,6,0.5")]
	public float VolumeDb { get; set; } = -6f;

	/// <summary>过滤短于该秒数的过场曲/音效曲。</summary>
	[Export(PropertyHint.Range, "0,600,1")]
	public float MinDurationSeconds { get; set; } = 45f;

	/// <summary>本地 mp3 缓存数量上限，超过后按最久未使用删除最旧的。</summary>
	[ExportGroup("缓存")]
	[Export(PropertyHint.Range, "1,1000,1")]
	public int CacheMaxSongs { get; set; } = 10;

	/// <summary>曲名跑马灯滚动速度（像素/秒）；设为 0 则只裁切不滚动。</summary>
	[ExportGroup("曲名 HUD")]
	[Export(PropertyHint.Range, "0,200,1")]
	public float MarqueeSpeed { get; set; } = 42f;

	/// <summary>跑马灯循环滚动时首尾曲名之间的间隔。</summary>
	[Export]
	public string MarqueeGap { get; set; } = "　　";

	private SongInfo? _current;
	private bool _paused;
	private bool _muted;
	private float _volumeDb = -6f;
	private float _volumeBeforeMute = -6f;
	private int _minDurationMs = 45000;
	private int _cacheMaxSongs = 10;
	private long _playlistId = 9110196326;

	private readonly List<SongInfo> _songs = [];
	private List<SongInfo> _queue = [];
	private int _queueIndex = -1;
	private List<SongInfo>? _pendingShuffle;

	private AudioStreamPlayer _player = null!;
	private CanvasLayer _hudLayer = null!;
	private Control _hudClip = null!;
	private Label _hudLabel = null!;
	private string? _statusText;
	private string _tempText = "";
	private ulong _tempUntil;
	private ulong _retryAtMsec;
	private int _generation;
	private bool _loading;
	private string _marqueeDisplayedText = "";
	private double _marqueeTime;
	private double _marqueeCycleWidth;
	private bool _marqueeActive;

	// ---------------------------------------------------------------- 生命周期

	public override void _Ready() {
		// autoload 需在 SceneTree 暂停（特殊公告/暂停）时继续播放与响应快捷键。
		ProcessMode = ProcessModeEnum.Always;

		_playlistId = PlaylistId;
		_volumeDb = VolumeDb;
		_volumeBeforeMute = _volumeDb;
		_minDurationMs = Math.Max(0, (int)(MinDurationSeconds * 1000f));
		_cacheMaxSongs = Math.Clamp(CacheMaxSongs, 1, 10000);

		_player = GetNodeOrNull<AudioStreamPlayer>("MusicStream") ?? new AudioStreamPlayer {
			Name = "MusicStream",
			ProcessMode = ProcessModeEnum.Always,
			VolumeDb = _volumeDb,
			Bus = "Master"
		};
		if (_player.GetParent() is null) AddChild(_player);
		_player.ProcessMode = ProcessModeEnum.Always;
		_player.VolumeDb = _volumeDb;
		_player.Bus = "Master";
		_player.Finished += OnStreamFinished;

		CreateHud();

		if (!Enabled) {
			_statusText = "♪ 音乐已关闭";
			UpdateHud();
			return;
		}

		_statusText = "♪ 音乐准备中…";
		UpdateHud();
		PruneCache(); // 清理历史超量缓存（默认最多保留 10 首）
		_ = InitializeAsync();
	}

	public override void _ExitTree() {
		if (_player is not null) {
			_player.Finished -= OnStreamFinished;
			_player.Stop();
		}
	}

	/// <summary>HUD 节点优先取场景（scenes/MusicPlayer.tscn）中已有的 MusicHud/MusicClip/MusicLabel，
	/// 位置、尺寸、字体与颜色均由场景节点属性决定，可在编辑器中直接调整；仅在节点缺失时运行时补建默认节点。</summary>
	private void CreateHud() {
		// 放在 TransitionLayer(layer=5) 之下，黑幕转场时随遮罩一起隐去；高于开场说明层与 HUD。
		_hudLayer = GetNodeOrNull<CanvasLayer>("MusicHud") ?? new CanvasLayer { Name = "MusicHud", Layer = 4 };
		if (_hudLayer.GetParent() is null) AddChild(_hudLayer);
		_hudClip = _hudLayer.GetNodeOrNull<Control>("MusicClip") ?? new Control {
			Name = "MusicClip",
			OffsetLeft = 30f,
			OffsetTop = 1050f,
			OffsetRight = 390f,
			OffsetBottom = 1074f,
			ClipContents = true,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		if (_hudClip.GetParent() is null) _hudLayer.AddChild(_hudClip);
		_hudClip.ClipContents = true;
		_hudClip.MouseFilter = Control.MouseFilterEnum.Ignore;
		_hudLabel = _hudClip.GetNodeOrNull<Label>("MusicLabel") ?? new Label {
			Name = "MusicLabel",
			Size = _hudClip.Size,
			HorizontalAlignment = HorizontalAlignment.Left,
			VerticalAlignment = VerticalAlignment.Center,
			ClipText = false,
			TextOverrunBehavior = TextServer.OverrunBehavior.NoTrimming,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		if (_hudLabel.GetParent() is null) _hudClip.AddChild(_hudLabel);
		if (!_hudLabel.HasThemeFontSizeOverride("font_size")) _hudLabel.AddThemeFontSizeOverride("font_size", 15);
		if (!_hudLabel.HasThemeColorOverride("font_color")) _hudLabel.AddThemeColorOverride("font_color", new Color(0.72f, 0.78f, 0.88f, 0.80f));
		_hudLabel.Position = Vector2.Zero;
		_hudLabel.HorizontalAlignment = HorizontalAlignment.Left;
		_hudLabel.VerticalAlignment = VerticalAlignment.Center;
		_hudLabel.ClipText = false;
		_hudLabel.TextOverrunBehavior = TextServer.OverrunBehavior.NoTrimming;
		_hudLabel.MouseFilter = Control.MouseFilterEnum.Ignore;
		SetHudText("♪ 音乐准备中…", false);
	}

	/// <summary>更新 HUD 文案；正在播放/暂停/静音中的曲名（含短曲名）启用跑马灯循环滚动，
	/// 音量提示、加载中、网络错误等临时/状态文字则静态显示不滚动。</summary>
	private void SetHudText(string text, bool scroll) {
		if (_hudLabel is null || text == _marqueeDisplayedText) return;
		_marqueeDisplayedText = text;
		_marqueeTime = 0.0;
		_hudLabel.Position = new Vector2(0f, 0f);
		if (string.IsNullOrEmpty(text)) {
			_hudLabel.Text = "";
			_hudLabel.Size = new Vector2(1f, _hudClip.Size.Y);
			_marqueeCycleWidth = 0.0;
			_marqueeActive = false;
			return;
		}
		float textWidth = MeasureHudText(text);
		if (scroll && MarqueeSpeed > 0f) {
			float gapWidth = MeasureHudText(MarqueeGap);
			float cycleWidth = textWidth + gapWidth;
			// 把「曲名 + 间隔」重复足够多份，铺满「裁切宽度 + 一个滚动周期」，
			// 这样无论曲名多短，从右侧滚入时都是逐字平滑出现，不会在周期回绕时突然冒出多个字。
			int copies = Math.Max(2, 1 + (int)MathF.Ceiling(_hudClip.Size.X / Math.Max(cycleWidth, 1f)));
			var builder = new System.Text.StringBuilder();
			for (int i = 0; i < copies; i++) builder.Append(text).Append(MarqueeGap);
			_hudLabel.Text = builder.ToString();
			_hudLabel.Size = new Vector2(copies * cycleWidth, _hudClip.Size.Y);
			_marqueeCycleWidth = cycleWidth;
			_marqueeActive = _marqueeCycleWidth > 0.0;
		} else {
			// 临时状态/状态提示：静态左对齐显示，不滚动。
			_hudLabel.Text = text;
			_hudLabel.Size = new Vector2(Math.Max(textWidth, 1f), _hudClip.Size.Y);
			_marqueeCycleWidth = 0.0;
			_marqueeActive = false;
		}
	}

	private float MeasureHudText(string text) {
		Font? font = _hudLabel.GetThemeFont("font");
		if (font is null) {
			return _hudLabel.GetMinimumSize().X;
		}
		int fontSize = _hudLabel.GetThemeFontSize("font_size");
		if (fontSize <= 0) fontSize = 15;
		return font.GetStringSize(text, HorizontalAlignment.Left, -1f, fontSize).X;
	}

	/// <summary>按帧推进跑马灯位置；使用 delta 累加，录制 --write-movie 时也保持平滑。</summary>
	private void AdvanceMarquee(double delta) {
		if (!_marqueeActive || _hudLabel is null || _marqueeCycleWidth <= 0.0) return;
		if (MarqueeSpeed <= 0f) return;
		_marqueeTime += delta;
		float x = -(float)((_marqueeTime * MarqueeSpeed) % _marqueeCycleWidth);
		_hudLabel.Position = new Vector2(x, 0f);
	}

	// ---------------------------------------------------------------- 输入

	public override void _Input(InputEvent @event) {
		if (!Enabled) return;
		if (@event is not InputEventKey { Pressed: true, Echo: false } key) return;
		Key code = key.PhysicalKeycode != Key.None ? key.PhysicalKeycode : key.Keycode;
		switch (code) {
			case Key.F7:
				TogglePause();
				break;
			case Key.F8:
				if (_songs.Count > 0) _ = PlayNextAsync();
				break;
			case Key.F9:
				CycleVolume();
				break;
			case Key.F10:
				ToggleMute();
				break;
		}
	}

	private void TogglePause() {
		if (_current is null || _player.Stream is null) return;
		_paused = !_paused;
		_player.StreamPaused = _paused;
		UpdateHud();
	}

	private void CycleVolume() {
		int index = 0;
		for (int i = 0; i < VolumeStepsDb.Length; i++) {
			if (_volumeDb >= VolumeStepsDb[i]) index = i;
		}
		index = (index + 1) % VolumeStepsDb.Length;
		_volumeDb = VolumeStepsDb[index];
		ApplyVolume();
		ShowTempStatus($"♪ 音量 {_volumeDb:0.#} dB" + (_muted ? " [静音]" : ""));
	}

	private void ToggleMute() {
		_muted = !_muted;
		if (!_muted) {
			// 取消静音时恢复之前的音量（若之前被静音时改过音量，则使用当前 _volumeDb）。
			ApplyVolume();
		} else {
			_volumeBeforeMute = _volumeDb;
			_player.VolumeDb = -80f;
		}
		ShowTempStatus($"♪ 音量 {_volumeDb:0.#} dB" + (_muted ? " [静音]" : ""));
	}

	private void ApplyVolume() {
		_player.VolumeDb = _muted ? -80f : _volumeDb;
	}

	private void ShowTempStatus(string text) {
		_tempText = text;
		_tempUntil = Time.GetTicksMsec() + 1800;
		UpdateHud();
	}

	// ---------------------------------------------------------------- 歌单拉取与缓存

	private async Task InitializeAsync() {
		int gen = ++_generation;
		_loading = true;
		UpdateHud();
		try {
			List<SongInfo> songs = await LoadPlaylistAsync();
			if (gen != _generation) return;
			_songs.Clear();
			_songs.AddRange(songs);
			_queue = BuildShuffledOrder(null);
			// 启动首曲优先从本地缓存中随机挑选，避免第一首在线下载等待。
			SongInfo? cachedFirst = PickCachedFirst(_songs);
			if (cachedFirst is not null) {
				int cachedIndex = _queue.FindIndex(s => s.Id == cachedFirst.Id);
				if (cachedIndex > 0) (_queue[0], _queue[cachedIndex]) = (_queue[cachedIndex], _queue[0]);
			}
			_queueIndex = -1;
			_pendingShuffle = null;
			if (_songs.Count == 0) {
				_statusText = "♪ 暂无可播放曲目";
				_retryAtMsec = Time.GetTicksMsec() + 30000;
				return;
			}
			_retryAtMsec = 0;
		} catch (Exception e) {
			if (gen == _generation) {
				GD.PrintErr($"[MusicPlayer] 获取歌单失败：{e.Message}");
				_statusText = "♪ 歌单获取失败，稍后重试";
				_retryAtMsec = Time.GetTicksMsec() + 15000;
			}
			return;
		} finally {
			if (gen == _generation) _loading = false;
		}
		if (gen == _generation) {
			_ = PlayNextAsync();
		}
	}

	private async Task<List<SongInfo>> LoadPlaylistAsync() {
		string cacheFile = PlaylistCachePath(_playlistId);
		PlaylistCache? cache = ReadPlaylistCache(cacheFile);
		if (cache is not null && cache.Songs.Count > 0) {
			List<SongInfo> filtered = FilterSongs(cache.Songs);
			if (filtered.Count > 0) {
				long age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - cache.FetchedAtUnix;
				if (age > CacheFreshSeconds) {
					_ = RefreshCacheAsync(cacheFile);
				}
				return filtered;
			}
		}
		List<SongInfo> songs = await FetchPlaylistSongsAsync(_playlistId);
		if (songs.Count > 0) {
			WritePlaylistCache(cacheFile, _playlistId, songs);
		}
		return FilterSongs(songs);
	}

	private async Task RefreshCacheAsync(string cacheFile) {
		try {
			List<SongInfo> songs = await FetchPlaylistSongsAsync(_playlistId);
			if (songs.Count > 0) {
				WritePlaylistCache(cacheFile, _playlistId, songs);
			}
		} catch (Exception e) {
			GD.PrintErr($"[MusicPlayer] 刷新歌单缓存失败：{e.Message}");
		}
	}

	private List<SongInfo> FilterSongs(List<SongInfo> songs) {
		var result = new List<SongInfo>(songs.Count);
		var seen = new HashSet<long>();
		foreach (SongInfo song in songs) {
			if (song.Id <= 0 || string.IsNullOrWhiteSpace(song.Name)) continue;
			if (song.Fee == 0) continue; // fee=0 的免费曲目外链实测已失效（跳转 /404）
			if (song.DurationMs > 0 && song.DurationMs < _minDurationMs) continue;
			if (!seen.Add(song.Id)) continue;
			result.Add(song);
		}
		return result;
	}

	private static async Task<JsonDocument> GetJsonAsync(string url) {
		using HttpResponseMessage resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
		if (!resp.IsSuccessStatusCode) {
			throw new HttpRequestException($"HTTP {(int)resp.StatusCode} {url}");
		}
		await using Stream stream = await resp.Content.ReadAsStreamAsync();
		return await JsonDocument.ParseAsync(stream);
	}

	private static async Task<List<SongInfo>> FetchPlaylistSongsAsync(long playlistId) {
		var ids = new List<long>();
		using (JsonDocument doc = await GetJsonAsync($"https://music.163.com/api/v6/playlist/detail?id={playlistId}&n=1&offset=0")) {
			if (!doc.RootElement.TryGetProperty("playlist", out JsonElement playlist)) return [];
			if (!playlist.TryGetProperty("trackIds", out JsonElement trackIds) || trackIds.ValueKind != JsonValueKind.Array) return [];
			var seen = new HashSet<long>();
			foreach (JsonElement item in trackIds.EnumerateArray()) {
				if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out JsonElement idProp) && idProp.TryGetInt64(out long id) && seen.Add(id)) {
					ids.Add(id);
				}
			}
		}
		if (ids.Count == 0) return [];
		using var gate = new SemaphoreSlim(MaxDetailConcurrency);
		var tasks = new List<Task<List<SongInfo>>>();
		for (int offset = 0; offset < ids.Count; offset += DetailBatchSize) {
			var batch = ids.GetRange(offset, Math.Min(DetailBatchSize, ids.Count - offset));
			tasks.Add(FetchSongBatchAsync(batch, gate));
		}
		var songs = new List<SongInfo>(ids.Count);
		foreach (List<SongInfo> batchSongs in await Task.WhenAll(tasks)) {
			songs.AddRange(batchSongs);
		}
		return songs;
	}

	private static async Task<List<SongInfo>> FetchSongBatchAsync(List<long> ids, SemaphoreSlim gate) {
		await gate.WaitAsync();
		try {
			string jsonIds = JsonSerializer.Serialize(ids);
			string url = "https://music.163.com/api/song/detail?ids=" + Uri.EscapeDataString(jsonIds);
			using JsonDocument doc = await GetJsonAsync(url);
			var result = new List<SongInfo>(ids.Count);
			if (!doc.RootElement.TryGetProperty("songs", out JsonElement songsEl) || songsEl.ValueKind != JsonValueKind.Array) return result;
			foreach (JsonElement el in songsEl.EnumerateArray()) {
				long id = el.TryGetProperty("id", out JsonElement idProp) && idProp.TryGetInt64(out long idVal) ? idVal : 0;
				if (id == 0) continue;
				string name = el.TryGetProperty("name", out JsonElement nameProp) ? (nameProp.GetString() ?? "") : "";
				int duration = el.TryGetProperty("duration", out JsonElement durationProp) && durationProp.TryGetInt32(out int durationVal) ? durationVal : 0;
				int fee = el.TryGetProperty("fee", out JsonElement feeProp) && feeProp.TryGetInt32(out int feeVal) ? feeVal : 8;
				string artist = "";
				if (el.TryGetProperty("artists", out JsonElement artistsProp) && artistsProp.ValueKind == JsonValueKind.Array) {
					var names = new List<string>();
					foreach (JsonElement a in artistsProp.EnumerateArray()) {
						if (a.TryGetProperty("name", out JsonElement artistName) && artistName.GetString() is { Length: > 0 } nm) {
							names.Add(nm);
						}
					}
					if (names.Count > 0) {
						artist = names.Count <= 2 ? string.Join(" / ", names) : string.Join(" / ", names.GetRange(0, 2)) + " 等";
					}
				}
				result.Add(new SongInfo { Id = id, Name = name, Artist = artist, DurationMs = duration, Fee = fee });
			}
			return result;
		} finally {
			gate.Release();
		}
	}

	private static string CacheDir => Path.Combine(OS.GetUserDataDir(), "music");

	private static string PlaylistCachePath(long playlistId) => Path.Combine(CacheDir, $"playlist_{playlistId}.json");

	private static string TrackPath(long trackId) => Path.Combine(CacheDir, $"{trackId}.mp3");

	/// <summary>
	/// 缓存数量上限控制：mp3 文件超过 music/cache_max_songs（默认 10）时，按最后访问/写入时间从旧到新删除。
	/// 当前正在播放、刚写入及队列下一首（正在预取）的文件不会被删除。
	/// </summary>
	private void PruneCache(params long[] keepIds) {
		try {
			if (!Directory.Exists(CacheDir)) return;
			var files = new List<(string Path, long Id, DateTime WriteTime)>();
			foreach (string path in Directory.EnumerateFiles(CacheDir, "*.mp3")) {
				if (!long.TryParse(Path.GetFileNameWithoutExtension(path), out long id)) continue;
				try {
					files.Add((path, id, File.GetLastWriteTimeUtc(path)));
				} catch (IOException) { }
			}
			if (files.Count <= _cacheMaxSongs) return;
			files.Sort((a, b) => a.WriteTime.CompareTo(b.WriteTime));
			var keep = new HashSet<long>(keepIds);
			if (_current is not null) keep.Add(_current.Id);
			if (PeekNextSong() is { } next) keep.Add(next.Id);
			int remaining = files.Count;
			foreach (var file in files) {
				if (remaining <= _cacheMaxSongs) break;
				if (keep.Contains(file.Id)) continue;
				try {
					File.Delete(file.Path);
					remaining--;
				} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
					GD.PrintErr($"[MusicPlayer] 清理旧缓存 {file.Id} 失败：{e.Message}");
				}
			}
		} catch (Exception e) {
			GD.PrintErr($"[MusicPlayer] 清理音乐缓存失败：{e.Message}");
		}
	}

	private static void TouchCacheFile(string path) {
		try {
			File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
		} catch (Exception e) {
			GD.PrintErr($"[MusicPlayer] 更新缓存访问时间失败：{e.Message}");
		}
	}

	private static PlaylistCache? ReadPlaylistCache(string path) {
		try {
			if (!File.Exists(path)) return null;
			string text = File.ReadAllText(path);
			return JsonSerializer.Deserialize<PlaylistCache>(text);
		} catch (Exception e) {
			GD.PrintErr($"[MusicPlayer] 读取歌单缓存失败：{e.Message}");
			return null;
		}
	}

	private static void WritePlaylistCache(string path, long playlistId, List<SongInfo> songs) {
		try {
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			string temp = path + ".tmp";
			var cache = new PlaylistCache {
				PlaylistId = playlistId,
				FetchedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
				Songs = songs
			};
			File.WriteAllText(temp, JsonSerializer.Serialize(cache));
			File.Move(temp, path, overwrite: true);
		} catch (Exception e) {
			GD.PrintErr($"[MusicPlayer] 写入歌单缓存失败：{e.Message}");
		}
	}

	// ---------------------------------------------------------------- 播放队列

	private List<SongInfo> BuildShuffledOrder(SongInfo? avoidFirst) {
		var list = new List<SongInfo>(_songs);
		for (int i = list.Count - 1; i > 0; i--) {
			int j = Random.Shared.Next(i + 1);
			(list[i], list[j]) = (list[j], list[i]);
		}
		if (avoidFirst is not null && list.Count > 1 && list[0].Id == avoidFirst.Id) {
			int swap = Random.Shared.Next(1, list.Count);
			(list[0], list[swap]) = (list[swap], list[0]);
		}
		return list;
	}

	/// <summary>从本地缓存（music/*.mp3）中随机挑选一首存在于当前歌单且大小有效的曲目，
	/// 作为启动首曲直接命中缓存，避免首次等待在线下载。</summary>
	private static SongInfo? PickCachedFirst(List<SongInfo> songs) {
		if (!Directory.Exists(CacheDir)) return null;
		var byId = new Dictionary<long, SongInfo>(songs.Count);
		foreach (SongInfo song in songs) byId[song.Id] = song;
		var cached = new List<SongInfo>();
		try {
			foreach (string path in Directory.EnumerateFiles(CacheDir, "*.mp3")) {
				if (!long.TryParse(Path.GetFileNameWithoutExtension(path), out long id)) continue;
				if (!byId.TryGetValue(id, out SongInfo? song)) continue;
				try {
					if (new FileInfo(path).Length > PrefetchMinBytes) cached.Add(song);
				} catch (IOException) { }
			}
		} catch (Exception e) {
			GD.PrintErr($"[MusicPlayer] 扫描本地缓存失败：{e.Message}");
		}
		if (cached.Count == 0) return null;
		return cached[Random.Shared.Next(cached.Count)];
	}

	private SongInfo? NextSong() {
		if (_queue.Count == 0) return null;
		if (_queueIndex + 1 >= _queue.Count) {
			_queue = _pendingShuffle ?? BuildShuffledOrder(_current);
			_pendingShuffle = null;
			_queueIndex = 0;
		} else {
			_queueIndex++;
		}
		return _queue[_queueIndex];
	}

	private SongInfo? PeekNextSong() {
		if (_queue.Count == 0) return null;
		if (_queueIndex + 1 >= _queue.Count) {
			_pendingShuffle ??= BuildShuffledOrder(_current);
			return _pendingShuffle.Count > 0 ? _pendingShuffle[0] : null;
		}
		return _queue[_queueIndex + 1];
	}

	private void OnStreamFinished() {
		if (_paused) return;
		_current = null;
		if (!Enabled) return;
		_ = PlayNextAsync();
	}

	private async Task PlayNextAsync() {
		if (_songs.Count == 0) return;
		int gen = ++_generation;
		_loading = true;
		_player.Stop();
		_current = null;
		_paused = false;
		_statusText = "♪ 音乐加载中…";
		UpdateHud();

		SongInfo? played = null;
		try {
			int attempts = 0;
			int maxAttempts = Math.Min(_songs.Count, 16);
			while (attempts < maxAttempts) {
				if (gen != _generation) return;
				SongInfo? song = NextSong();
				if (song is null) break;
				attempts++;
				_statusText = $"♪ 加载中… {song.Name}";
				UpdateHud();
				DownloadResult result = await GetTrackBytesAsync(song);
				if (gen != _generation) return;
				if (!result.Ok) {
					if (result.Status == DownloadStatus.NetworkError) {
						_retryAtMsec = Time.GetTicksMsec() + 15000;
						_statusText = "♪ 网络不可用，稍后重试";
						UpdateHud();
						return;
					}
					continue; // 曲目不可用（外链 404/非 MP3），跳过
				}
				AudioStreamMP3? stream = AudioStreamMP3.LoadFromBuffer(result.Data!);
				if (gen != _generation) return;
				if (stream is null) continue;
				stream.Loop = false;
				_player.Stream = stream;
				_player.Play();
				_current = song;
				_paused = false;
				_statusText = null;
				_retryAtMsec = 0;
				UpdateHud();
				played = song;
				break;
			}
			if (gen == _generation && played is null) {
				_statusText = "♪ 暂无可播放曲目";
				_retryAtMsec = Time.GetTicksMsec() + 60000;
				UpdateHud();
			}
		} catch (Exception e) {
			if (gen == _generation) {
				GD.PrintErr($"[MusicPlayer] 播放出错：{e.Message}");
				_statusText = "♪ 音乐出错，稍后重试";
				_retryAtMsec = Time.GetTicksMsec() + 15000;
				UpdateHud();
			}
		} finally {
			if (gen == _generation) {
				_loading = false;
				if (played is not null) PrefetchNext();
			}
		}
	}

	private async void PrefetchNext() {
		try {
			SongInfo? next = PeekNextSong();
			if (next is null) return;
			string path = TrackPath(next.Id);
			if (File.Exists(path) && new FileInfo(path).Length > PrefetchMinBytes) return;
			DownloadResult res = await DownloadTrackAsync(next.Id);
			if (res.Ok) {
				try {
					Directory.CreateDirectory(CacheDir);
					await File.WriteAllBytesAsync(path, res.Data!);
					PruneCache(next.Id);
				} catch (Exception e) {
					GD.PrintErr($"[MusicPlayer] 预取缓存写入失败：{e.Message}");
				}
			}
		} catch (Exception e) {
			GD.PrintErr($"[MusicPlayer] 预取下一首失败：{e.Message}");
		}
	}

	// ---------------------------------------------------------------- 下载

	private static HttpClient CreateHttpClient() {
		var handler = new SocketsHttpHandler {
			AllowAutoRedirect = false, // 外链 302 到 http:// CDN，https→http 自动重定向不会被跟随，需手动升级为 https
			AutomaticDecompression = DecompressionMethods.All,
			ConnectTimeout = TimeSpan.FromSeconds(10),
			PooledConnectionLifetime = TimeSpan.FromMinutes(5)
		};
		var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
		client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
		client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", MusicReferer);
		return client;
	}

	private enum DownloadStatus {
		Ok,
		Unavailable,
		NetworkError
	}

	private readonly record struct DownloadResult(DownloadStatus Status, byte[]? Data) {
		public bool Ok => Status == DownloadStatus.Ok && Data is not null;
	}

	private async Task<DownloadResult> GetTrackBytesAsync(SongInfo song) {
		string path = TrackPath(song.Id);
		try {
			if (File.Exists(path) && new FileInfo(path).Length > PrefetchMinBytes) {
				byte[] cached = await File.ReadAllBytesAsync(path);
				if (IsMp3(cached)) {
					TouchCacheFile(path); // 命中缓存即刷新访问时间，供超量时按最久未使用淘汰
					return new DownloadResult(DownloadStatus.Ok, cached);
				}
			}
		} catch (Exception e) {
			GD.PrintErr($"[MusicPlayer] 读取缓存 {song.Id} 失败：{e.Message}");
		}
		DownloadResult result = await DownloadTrackAsync(song.Id);
		if (result.Ok) {
			try {
				Directory.CreateDirectory(CacheDir);
				await File.WriteAllBytesAsync(path, result.Data!);
				PruneCache(song.Id);
			} catch (Exception e) {
				GD.PrintErr($"[MusicPlayer] 写入缓存 {song.Id} 失败：{e.Message}");
			}
		}
		return result;
	}

	private static async Task<DownloadResult> DownloadTrackAsync(long id) {
		string url = $"https://music.163.com/song/media/outer/url?id={id}.mp3";
		try {
			for (int hop = 0; hop < 5; hop++) {
				using HttpResponseMessage resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
				int code = (int)resp.StatusCode;
				if (code is 301 or 302 or 303 or 307 or 308) {
					Uri? location = resp.Headers.Location;
					if (location is null) return new DownloadResult(DownloadStatus.Unavailable, null);
					string next = location.IsAbsoluteUri ? location.AbsoluteUri : new Uri(new Uri(url), location).AbsoluteUri;
					if (next.Contains("/404", StringComparison.Ordinal)) return new DownloadResult(DownloadStatus.Unavailable, null);
					if (next.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) {
						next = "https://" + next[7..];
					}
					url = next;
					continue;
				}
				if (code != 200) return new DownloadResult(DownloadStatus.Unavailable, null);
				string mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
				if (mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || mediaType.Contains("json", StringComparison.OrdinalIgnoreCase)) {
					return new DownloadResult(DownloadStatus.Unavailable, null);
				}
				byte[] bytes = await resp.Content.ReadAsByteArrayAsync();
				return IsMp3(bytes) ? new DownloadResult(DownloadStatus.Ok, bytes) : new DownloadResult(DownloadStatus.Unavailable, null);
			}
			return new DownloadResult(DownloadStatus.Unavailable, null);
		} catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) {
			GD.PrintErr($"[MusicPlayer] 下载曲目 {id} 网络错误：{e.Message}");
			return new DownloadResult(DownloadStatus.NetworkError, null);
		}
	}

	private static bool IsMp3(byte[] data) {
		if (data.Length < 1024) return false;
		if (data[0] == (byte)'I' && data[1] == (byte)'D' && data[2] == (byte)'3') return true;
		return data[0] == 0xFF && (data[1] & 0xE0) == 0xE0;
	}

	// ---------------------------------------------------------------- 每帧与 HUD

	public override void _Process(double delta) {
		AdvanceMarquee(delta);
		ulong now = Time.GetTicksMsec();
		if (_tempUntil != 0) {
			if (now >= _tempUntil) {
				_tempUntil = 0;
				UpdateHud();
			}
			return;
		}
		if (!Enabled || _loading) return;
		if (now < _retryAtMsec) return;
		if (_songs.Count == 0) {
			_ = InitializeAsync();
		} else if (_current is null && !_paused) {
			_ = PlayNextAsync();
		}
	}

	private void UpdateHud() {
		if (_hudLabel is null) return;
		string text;
		bool scroll = false;
		if (_tempUntil != 0 && Time.GetTicksMsec() < _tempUntil) {
			text = _tempText;
		} else if (_current is not null) {
			text = (_paused ? "♫ 已暂停 · " : "♪ ") + _current.DisplayName + (_muted ? " [静音]" : "");
			scroll = true; // 仅曲名（含短曲名）滚动；临时状态与状态提示不滚
		} else if (!string.IsNullOrEmpty(_statusText)) {
			text = _statusText;
		} else {
			text = "♪ 音乐准备中…";
		}
		SetHudText(text, scroll);
	}

	// ---------------------------------------------------------------- 数据模型

	private sealed class SongInfo {
		public long Id { get; set; }
		public string Name { get; set; } = "";
		public string Artist { get; set; } = "";
		public int DurationMs { get; set; }
		public int Fee { get; set; }
		public string DisplayName => string.IsNullOrEmpty(Artist) ? Name : $"{Name} — {Artist}";
	}

	private sealed class PlaylistCache {
		public long PlaylistId { get; set; }
		public long FetchedAtUnix { get; set; }
		public List<SongInfo> Songs { get; set; } = [];
	}
}
