shader_type canvas_item;

uniform vec4 color_top : source_color = vec4(0.022, 0.030, 0.052, 1.0);
uniform vec4 color_bottom : source_color = vec4(0.015, 0.020, 0.037, 1.0);
uniform vec4 center_tint : source_color = vec4(0.085, 0.115, 0.190, 1.0);
uniform float vignette_strength = 0.0;

float hash21(vec2 p) {
	return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453);
}

void fragment() {
	vec2 uv = UV;
	vec3 col = mix(color_top.rgb, color_bottom.rgb, smoothstep(0.0, 1.0, uv.y));

	// 演武场中央的极淡冷色氛围光，压低对比度以避免暗部色带。
	vec2 p = (uv - vec2(0.5, 0.52)) * vec2(1.7778, 1.0);
	float glow = exp(-dot(p, p) * 4.6);
	col += center_tint.rgb * glow * 0.075;

	// 稀疏的静态星点（圆点，不含连续渐变）。
	vec2 starGrid = uv * vec2(110.0, 62.0);
	vec2 cell = floor(starGrid);
	float h = hash21(cell);
	vec2 offset = vec2(hash21(cell + 3.1), hash21(cell + 9.7)) * 0.6 + 0.2;
	float dot = smoothstep(0.07, 0.0, length(fract(starGrid) - offset));
	float speck = step(0.993, h) * (0.35 + 0.65 * hash21(cell + 7.3));
	col += vec3(0.35, 0.52, 0.72) * speck * dot * 0.26 * (0.4 + 0.6 * glow);

	// 场地四周的细边线冷光（场地范围 x 440..1480, y 20..1060）。
	float edge_x = min(abs(uv.x - 0.2292), abs(uv.x - 0.7708));
	float edge_y = min(abs(uv.y - 0.0185), abs(uv.y - 0.9815));
	float frame = exp(-edge_x * edge_x * 9000.0) * step(0.012, uv.y) * step(uv.y, 0.988);
	frame += exp(-edge_y * edge_y * 9000.0) * step(0.20, uv.x) * step(uv.x, 0.80);
	col += vec3(0.20, 0.30, 0.48) * frame * 0.12;

	// 场地外的两侧压暗，衬托观战面板。
	float arena = smoothstep(0.20, 0.235, uv.x) * (1.0 - smoothstep(0.765, 0.80, uv.x));
	col *= mix(0.62, 1.0, arena);

	// 暗角。
	vec2 vp = (uv - 0.5) * vec2(1.30, 1.0);
	float vignette = smoothstep(1.05, 0.30, length(vp));
	col *= mix(1.0 - vignette_strength, 1.0, vignette);

	COLOR = vec4(col, 1.0);
}
