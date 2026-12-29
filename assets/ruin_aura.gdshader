shader_type canvas_item;
render_mode unshaded, blend_add;

// 传承 / 禁地的外层灵光：继承期为柔和的阵营色呼吸晕，到期化作无主禁地后
// 变为逆旋的冷色符环与内吸涡旋；被武者血祭成长时（growth 增大）亮度与湍流增强。
uniform vec4 warm_tint : source_color = vec4(1.0, 0.87, 0.52, 1.0);
uniform vec4 cold_tint : source_color = vec4(0.62, 0.78, 1.0, 1.0);
uniform float mature : hint_range(0.0, 1.0) = 0.0;
uniform float growth : hint_range(0.0, 1.0) = 0.0;
uniform float intensity : hint_range(0.0, 2.0) = 1.0;

void fragment() {
	vec2 p = UV * 2.0 - 1.0;
	float r = length(p);
	float ang = atan(p.y, p.x);
	float t = TIME;
	float mask = 1.0 - smoothstep(0.86, 1.0, r);

	float pulse = 0.86 + 0.14 * sin(t * mix(2.2, 4.6, mature) + r * 6.0);
	// 柔和外晕
	float halo = exp(-pow((r - 0.55) / 0.24, 2.0));
	// 旋转符环：禁地状态下更密、更冷、更快
	float spokes = 0.5 + 0.5 * sin(ang * mix(8.0, 16.0, mature) + t * mix(0.7, 1.9, mature));
	float band_r = mix(0.66, 0.56, mature);
	float rune_band = smoothstep(0.06, 0.0, abs(r - band_r)) * smoothstep(0.55, 0.85, spokes);
	// 内缘逆旋弧
	float inner = smoothstep(0.40, 0.0, abs(r - 0.34)) * (0.5 + 0.5 * sin(ang * 6.0 - t * 1.6));
	// 禁地涡旋辐射
	float vortex = pow(max(1.0 - r, 0.0), 1.8)
		* smoothstep(0.2, 0.8, 0.5 + 0.5 * sin(ang * 3.0 + t * 1.4 + r * 8.0));

	vec3 col = mix(warm_tint.rgb, cold_tint.rgb, mature);
	// 成长后向吞没的武者阵营色偏移，并略微提亮。
	col = mix(col, cold_tint.rgb * 1.15 + warm_tint.rgb * 0.10, growth * 0.35);

	float a = halo * 0.30
		+ rune_band * mix(0.14, 0.40, mature)
		+ inner * 0.16
		+ vortex * mix(0.0, 0.36, mature) * (0.45 + growth * 0.55);
	a *= pulse * mask * intensity;
	COLOR = vec4(col * a, a);
}
