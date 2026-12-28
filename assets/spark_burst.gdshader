shader_type canvas_item;
render_mode unshaded, blend_add;

instance uniform float progress = 1.0;
instance uniform float seed = 0.0;

void fragment() {
	vec2 uv = UV * 2.0 - 1.0;
	float d = length(uv);
	float ang = atan(uv.y, uv.x) + seed * 6.28318;
	float rays = pow(abs(sin(ang * 4.0)), 14.0);
	rays += pow(abs(sin(ang * 4.0 + 0.78)), 14.0) * 0.55;
	float radius = mix(0.10, 0.86, progress);
	float band = smoothstep(0.15, 0.0, abs(d - radius)) * smoothstep(0.02, 0.10, d);
	float fade = pow(max(1.0 - progress, 0.0), 1.7);
	float a = clamp(rays * band * fade, 0.0, 1.0);
	COLOR = vec4(COLOR.rgb * a, a);
}
