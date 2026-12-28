shader_type canvas_item;
render_mode unshaded, blend_add;

uniform float fx_time = 0.0;
uniform float base_strength = 0.46;
uniform float hit_strength = 1.4;
uniform float hit_duration = 0.24;
instance uniform float hit_start = -100.0;

void fragment() {
	vec2 uv = UV * 2.0 - 1.0;
	float d = length(uv);
	float edge_mask = 1.0 - smoothstep(0.88, 1.0, d);

	// 主环周围的光晕，中心只保留很淡的底色，避免把名字糊掉。
	float ring_halo = exp(-pow((d - 0.50) / 0.24, 2.0)) * edge_mask;
	float outer = pow(max(1.0 - d, 0.0), 2.4) * 0.45 * edge_mask;
	float core = smoothstep(0.45, 0.0, d) * 0.16 * edge_mask;
	float hit = clamp(1.0 - (fx_time - hit_start) / hit_duration, 0.0, 1.0);
	hit *= hit;

	float shape = ring_halo * 0.62 + outer + core;
	float a = shape * (base_strength + hit * hit_strength);
	a = clamp(a, 0.0, 1.8);
	COLOR = vec4(COLOR.rgb * a, a);
}
