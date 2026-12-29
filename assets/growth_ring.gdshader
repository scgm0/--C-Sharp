shader_type canvas_item;
render_mode unshaded;

// 禁地成长进度环：MaxGrowth(24) 个刻度沿圆周排列，顶部为起点顺时针计数。
// progress 0..1 连续驱动刻度点亮（当前刻度按小数部分平滑填充），未点亮刻度保留低亮度底槽。
// flash_slot / flash_pulse 用于刚点亮的刻度一圈常驻衰减高亮（由 C# 确定性驱动，无随机）。
uniform float progress : hint_range(0.0, 1.0) = 0.0;
uniform vec4 tint : source_color = vec4(0.62, 0.78, 1.0, 0.95);
uniform vec4 dim_tint : source_color = vec4(0.55, 0.62, 0.78, 0.34);
uniform float ticks = 24.0;
uniform float flash_slot = -1.0;
uniform float flash_pulse : hint_range(0.0, 1.0) = 0.0;
uniform vec4 flash_tint : source_color = vec4(1.0, 0.93, 0.72, 1.0);

void fragment() {
	vec2 p = UV * 2.0 - 1.0;
	float r = length(p);
	// 细刻度环带（UV 半径约 0.72..0.98）
	float band = smoothstep(0.72, 0.78, r) * (1.0 - smoothstep(0.92, 0.98, r));
	// 0 在顶部，顺时针增加
	float ang = atan(p.x, -p.y);
	float u = ang < 0.0 ? ang + TAU : ang;
	float slot = u / TAU * ticks;
	float idx = floor(slot);
	float frac = fract(slot);
	// 刻度间留细缝
	float gap = smoothstep(0.10, 0.20, frac) * (1.0 - smoothstep(0.80, 0.90, frac));
	float lit_exact = clamp(progress, 0.0, 1.0) * ticks;
	float filled = clamp(lit_exact - idx, 0.0, 1.0);
	float pulse = 0.84 + 0.16 * sin(TIME * 2.6 - idx * 0.55);
	float flash = (abs(idx - flash_slot) < 0.5) ? clamp(flash_pulse, 0.0, 1.0) : 0.0;
	vec3 col = mix(dim_tint.rgb, tint.rgb, filled);
	col = mix(col, flash_tint.rgb, flash * 0.85);
	col *= 0.70 + 0.30 * filled;
	float alpha = mix(dim_tint.a, tint.a, filled) * band * gap;
	alpha *= mix(1.0, pulse, filled);
	alpha = clamp(alpha + flash * 0.55, 0.0, 1.0);
	COLOR = vec4(col * (1.0 + flash * 0.9), alpha);
}
