using System;
using Godot;

namespace 球武道.scripts;

/// <summary>
/// 机缘：由机缘发球区小球落入出生格后，在机缘出生点当前所在位置生成的可拾取资源。
/// 普通机缘（白色）：携带发球区小球累计的绝对属性数值，按绝对值增幅应用。
/// 百分比机缘（彩色，方案2）：禁忌之球陨落时由发球区彩色球生成，拾取后按武者小球自身当前属性的一定百分比提升。
/// 与机缘出生点彼此独立（出生点继续被小球撞动，机缘留在原地）；任意武者小球碰到即拾取并获得对应增幅。
/// </summary>
public partial class 机缘 : Area2D {
	public double 灵机数值 { get; private set; }
	public double 慧根数值 { get; private set; }
	public double 续命数值 { get; private set; }
	public double 凝脉数值 { get; private set; }
	public double 伤害数值 { get; private set; }
	public bool 百分比 { get; private set; }

	private float _time;
	private bool _picked;
	private bool _announcementDimmed;
	private MeshInstance2D _halo;
	private MeshInstance2D _ring;
	private MeshInstance2D _core;
	private static readonly Color AnnouncementDimColor = new(0.62f, 0.64f, 0.70f, 0.82f);

	/// <summary>机缘不再以单一「类型」决定效果：五类属性各自独立，任意非零项都会生效；名称按实际携带的属性集合生成。</summary>
	public void Setup(double 灵机, double 慧根, double 续命, double 凝脉, double 伤害, bool isPercent = false) {
		灵机数值 = 灵机;
		慧根数值 = 慧根;
		续命数值 = 续命;
		凝脉数值 = 凝脉;
		伤害数值 = 伤害;
		百分比 = isPercent;
	}

	private string CollectionName() {
		var names = new System.Collections.Generic.List<string>(4);
		if (灵机数值 > 0.0) names.Add("灵机");
		if (慧根数值 > 0.0) names.Add("慧根");
		if (续命数值 > 0.0) names.Add("续命");
		if (凝脉数值 > 0.0) names.Add("凝脉");
		return names.Count > 0 ? string.Join("·", names) : "机缘";
	}

	public override void _Ready() {
		// 碰撞层/掩码与监测开关已写入 scenes/机缘.tscn 根节点。
		_halo = GetNode<MeshInstance2D>("Halo");
		_ring = GetNode<MeshInstance2D>("Ring");
		_core = GetNodeOrNull<MeshInstance2D>("Core");
		BodyEntered += OnBodyEntered;
	}

	/// <summary>公告聚焦期间参与压暗：机缘不是公告目标时整体变暗，公告结束后恢复基础色（普通白 / 百分比彩色由 _Process 持续着色）。</summary>
	public void SetAnnouncementDim(bool dim) {
		if (_announcementDimmed == dim) return;
		_announcementDimmed = dim;
		if (百分比) {
			// 百分比机缘的彩色由 _Process 的 ApplyBaseTint 负责（压暗只降亮度），这里只记录状态。
			return;
		}
		Modulate = dim ? AnnouncementDimColor : Colors.White;
	}

	public override void _Process(double delta) {
		if (_picked) return;
		_time += (float)delta;
		if (_ring is not null) _ring.Rotation = _time * 0.8f;
		if (_halo is not null) _halo.Scale = Vector2.One * (0.34f + 0.04f * Mathf.Sin(_time * 2.2f));
		if (百分比) {
			Color rainbow = OpportunityZone.RainbowColor(_time);
			Color tint = _announcementDimmed
				? new Color(rainbow.R * 0.62f, rainbow.G * 0.64f, rainbow.B * 0.70f, 1f)
				: rainbow;
			ApplyTint(tint);
		} else if (!_announcementDimmed) {
			// 普通白色机缘：由根节点 Modulate 负责压暗/恢复，子节点保持白色。
		}
	}

	private void ApplyTint(Color tint) {
		if (_halo is not null) _halo.Modulate = new Color(tint.R, tint.G, tint.B, 0.55f);
		if (_ring is not null) _ring.Modulate = new Color(tint.R, tint.G, tint.B, 0.95f);
		if (_core is not null) _core.Modulate = new Color(tint.R, tint.G, tint.B, 1f);
	}

	private void OnBodyEntered(Node body) {
		if (_picked || body is not Ball ball) return;
		if (!GodotObject.IsInstanceValid(ball) || ball.已死 || !ball.IsInsideTree()) return;
		// 禁忌之球无法拾取机缘（普通与百分比机缘均不可），机缘保留在原地等待普通武者。
		if (ball.禁忌 || GlData.DuelActive) return;
		_picked = true;
		ApplyTo(ball);
		Color fxColor = 百分比 ? OpportunityZone.RainbowColor(_time) : Colors.White;
		VisualFx.Pickup(GlobalPosition, fxColor);
		QueueFree();
	}

	private void ApplyTo(Ball ball) {
		if (百分比) {
			ApplyPercentTo(ball);
			return;
		}
		string typeName = CollectionName();
		var gains = new System.Collections.Generic.List<string>(4);
		if (灵机数值 > 0.0) {
			if (ball.禁忌) {
				double gain = Mathf.Max(灵机数值 * 0.1, 0.1);
				ball.应用属性(设定.属性名.资质, gain);
				gains.Add($"资质 +{FormatAmount(gain)}");
			} else {
				ball.应用属性(设定.属性名.修为, 灵机数值);
				gains.Add($"修为 +{FormatAmount(灵机数值)}");
			}
		}
		if (慧根数值 > 0.0) {
			ball.应用属性(设定.属性名.资质, 慧根数值);
			gains.Add($"资质 +{FormatAmount(慧根数值)}");
		}
		if (续命数值 > 0.0) {
			if (ball.禁忌) {
				int gain = Mathf.Max(Mathf.CeilToInt(续命数值 * 0.5), 1);
				ball.应用属性(设定.属性名.生命上限, gain);
				ball.应用属性(设定.属性名.生命, gain);
				gains.Add($"生命上限 +{gain}");
			} else {
				int lifespan = Mathf.CeilToInt(续命数值);
				int life = Mathf.Max(Mathf.CeilToInt(ball.生命上限 * 0.2), 1);
				ball.应用属性(设定.属性名.寿命, lifespan);
				ball.应用属性(设定.属性名.生命, life);
				gains.Add($"寿命 +{lifespan}");
			}
		}
		if (凝脉数值 > 0.0) {
			int cap = Mathf.Max(Mathf.CeilToInt(凝脉数值), 1);
			ball.应用属性(设定.属性名.生命上限, cap);
			ball.应用属性(设定.属性名.生命, cap);
			gains.Add($"生命上限 +{cap}");
		}
		if (伤害数值 > 0.0) {
			ball.应用属性(设定.属性名.伤害, 伤害数值);
			gains.Add($"伤害 +{FormatAmount(伤害数值)}");
		}
		if (gains.Count > 0) {
			GlData.MainLog(
				$"[color={ball.BodyColor.ToHtml()}][font_size=21]{ball.名字}【{ball.RealmName}】[/font_size][/color]拾取了[color=#ffffff][font_size=21]【机缘·{typeName}】[/font_size][/color]，{string.Join("，", gains)}",
				false);
		}
	}

	/// <summary>
	/// 方案2：百分比机缘——按拾取者自身当前属性的一定百分比提升（确定性，无随机暴击）。
	/// 禁忌球无寿命/修为：对应类别按现有机缘规则折算（灵机→少量资质，续命→生命上限+生命）。
	/// </summary>
	private void ApplyPercentTo(Ball ball) {
		string typeName = CollectionName();
		Color fxColor = OpportunityZone.RainbowColor(_time);
		string fxHex = fxColor.ToHtml(false);
		var gains = new System.Collections.Generic.List<string>(5);
		if (灵机数值 > 0.0) {
			double pct = 灵机数值 / 100.0;
			if (ball.禁忌) {
				double gain = Mathf.Max(Mathf.Snapped(ball.资质 * pct * 0.1, 0.1), 0.1);
				ball.应用属性(设定.属性名.资质, gain);
				gains.Add($"资质 +{灵机数值:F0}%（+{FormatAmount(gain)}）");
			} else {
				double baseVal = ball.修为上限;
				double gain = Mathf.Max(Mathf.Snapped(baseVal * pct, 0.1), 0.1);
				ball.应用属性(设定.属性名.修为, gain);
				gains.Add($"修为 +{灵机数值:F0}%（+{FormatAmount(gain)}）");
			}
		}
		if (慧根数值 > 0.0) {
			double pct = 慧根数值 / 100.0;
			double gain = Mathf.Max(Mathf.Snapped(ball.资质 * pct, 0.1), 0.1);
			ball.应用属性(设定.属性名.资质, gain);
			gains.Add($"资质 +{慧根数值:F0}%（+{FormatAmount(gain)}）");
		}
		if (续命数值 > 0.0) {
			double pct = 续命数值 / 100.0;
			if (ball.禁忌) {
				int gain = Mathf.Max(Mathf.CeilToInt(ball.生命上限 * pct * 0.5), 1);
				ball.应用属性(设定.属性名.生命上限, gain);
				ball.应用属性(设定.属性名.生命, gain);
				gains.Add($"生命上限 +{续命数值:F0}%（+{gain}）");
			} else {
				int lifespan = Mathf.Max(Mathf.CeilToInt(ball.寿命 * pct), 1);
				int life = Mathf.Max(Mathf.CeilToInt(ball.生命上限 * (0.2 + pct)), 1);
				ball.应用属性(设定.属性名.寿命, lifespan);
				ball.应用属性(设定.属性名.生命, life);
				gains.Add($"寿命 +{续命数值:F0}%（+{lifespan}）");
			}
		}
		if (凝脉数值 > 0.0) {
			double pct = 凝脉数值 / 100.0;
			int cap = Mathf.Max(Mathf.CeilToInt(ball.生命上限 * pct), 1);
			ball.应用属性(设定.属性名.生命上限, cap);
			ball.应用属性(设定.属性名.生命, cap);
			gains.Add($"生命上限 +{凝脉数值:F0}%（+{cap}）");
		}
		if (伤害数值 > 0.0) {
			double pct = 伤害数值 / 100.0;
			double gain = Mathf.Max(Mathf.Snapped(ball.伤害 * pct, 0.1), 0.1);
			ball.应用属性(设定.属性名.伤害, gain);
			gains.Add($"伤害 +{伤害数值:F0}%（+{FormatAmount(gain)}）");
		}
		if (gains.Count > 0) {
			string text = $"[color={ball.BodyColor.ToHtml()}][font_size=21]{ball.名字}【{ball.RealmName}】[/font_size][/color]拾取了[color=#{fxHex}][font_size=21]【百分比机缘·{typeName}】[/font_size][/color]，{string.Join("，", gains)}";
			// 特殊（百分比）机缘拾取：发布一般公告（同时写入江湖纪事日志），并标记拾取者。
			GlData.Announce(text, AnnouncementKind.Other, ball.CreateAnnouncementSubject(AnnouncementRole.Subject));
		}
	}

	private static string FormatAmount(double amount) {
		return Math.Abs(amount) < 10.0 ? amount.ToString("F1") : Mathf.Round(amount).ToString();
	}
}
