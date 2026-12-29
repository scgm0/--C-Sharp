shader_type canvas_item;
render_mode blend_add, unshaded;

void fragment() {
	vec2 p = UV * 2.0 - 1.0;
	float d = length(p);
	float halo = pow(max(1.0 - d, 0.0), 2.5);
	float core = smoothstep(0.38, 0.0, d);
	float a = halo * 0.75 + core * 0.85;
	COLOR = vec4(COLOR.rgb * (0.55 + core * 1.7), clamp(a, 0.0, 1.0));
}
