shader_type canvas_item;
render_mode unshaded, blend_add;

instance uniform float progress = 1.0;
instance uniform float thickness = 0.10;

void fragment() {
	vec2 uv = UV * 2.0 - 1.0;
	float d = length(uv);
	float radius = mix(0.16, 0.88, progress);
	float edge = smoothstep(thickness, 0.0, abs(d - radius));
	float inner = smoothstep(radius, radius - 0.20, d) * (1.0 - smoothstep(radius, radius + 0.03, d));
	float fade = pow(max(1.0 - progress, 0.0), 1.5);
	float a = (edge + inner * 0.28) * fade;
	COLOR = vec4(COLOR.rgb * a, a);
}
