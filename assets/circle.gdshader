shader_type canvas_item;

uniform float outer_radius :hint_range(0., 1.) = 1.0;
uniform float inner_radius :hint_range(0., 1.) = 0.75;
uniform float turn :hint_range(0., 1.) = 0.0;
uniform float blur :hint_range(0., 1., .0001) = 0.005;
uniform float fill_ratio :hint_range(0., 1.) = 0.75;

float remap(float i_min, float i_max, float o_min, float o_max, float val) {
	float t = (val - i_min) / (i_max - i_min);
	return o_min + (o_max - o_min) * t;
}

vec2 rotate_uv(vec2 uv, vec2 pivot, float rotation) {
    float cosa = cos(rotation);
    float sina = sin(rotation);
    uv -= pivot;
    return vec2(
        cosa * uv.x - sina * uv.y,
        cosa * uv.y + sina * uv.x
    ) + pivot;
}

float circle(vec2 uv, float value)
{
	float d = length(uv);
	float t = smoothstep(
		inner_radius + blur,
		inner_radius - blur,
		d
	) - smoothstep(
		outer_radius + blur,
		outer_radius - blur,
		d
	);

	return t;
}

float mask(vec2 uv, float value)
{
	if (value <= 0.0) return 0.0;
	if (value >= 1.0) return 1.0;
	float radius = max(length(uv), 0.0001);
	// 用连续余弦表示与正上方的夹角，避免 atan 在接缝处跳变导致圆环出现缺口；
	// fill_ratio 0..1 表示从底部中心向两侧扩张的圆弧，0.5 为下半圆，1 为完整圆环。
	float angle_cos = -uv.y / radius;
	float threshold = cos(value * PI);
	float aa = fwidth(angle_cos) * 1.15 + 0.0005;
	return smoothstep(threshold - aa, threshold + aa, angle_cos);
}

void fragment() {
	vec2 uv = (UV * 2.0) - 1.0;
	vec2 origin = vec2(0.0, 0.0);
	uv = rotate_uv(uv, origin, turn * TAU);
	float t = mask(uv, fill_ratio);
	float c = circle(uv, 0.5);
	COLOR *= vec4(t * c);
}