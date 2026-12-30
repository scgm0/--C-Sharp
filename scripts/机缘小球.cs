using System;
using System.Collections.Generic;
using Godot;

namespace 球武道.scripts;

/// <summary>
/// 机缘发球区中的一颗机缘小球（独立场景，不池化；可同时存在多颗）。
/// 从发球区顶部出发，受重力下落，被旋转小方块阵列反弹而随机变向；
/// 落入属性格时叠加该格属性并回到顶部重新下落，落入出生格时飞向机缘出生点并化作机缘。
/// 普通球（方案1）：初始属性由覆灭前禁地的遗泽快照决定，属性格每次叠加初始值的固定百分比（线性、非复利）。
/// 百分比球（方案2）：禁忌陨落时投下的彩色球，携带百分比属性，落属性格叠加百分比幅度。
/// </summary>
public partial class 机缘小球 : Node2D {
	private const float CellInitialPercent = 0.20f;
	private const float Percent灵机 = 8f;
	private const float Percent慧根 = 5f;
	private const float Percent续命 = 8f;
	private const float Percent凝脉 = 8f;
	private const float Percent伤害 = 4f;
	private const float TipBoxWidth = 160f;
	private const float TipBoxHeight = 26f;
	private const float TipFadeDuration = 0.22f;

	private OpportunityZone _zone;
	private bool _isPercent;
	private bool _hasLegacy;
	private GlData.RuinLegacySnapshot _legacy;
	private GlData.TabooLegacySnapshot _tabooLegacy;
	private bool _active;
	private bool _flightActive;
	private float _flightT;
	private Vector2 _flightStartScreen;
	private Vector2 _flightScreenPos;
	private Vector2 _flightLocalPos;
	private float _time;
	private Vector2 _ballPos;
	private Vector2 _ballVel;
	private OpportunityZone.机缘类型 _kind;
	private float _secondary;
	private float _attr灵机;
	private float _attr慧根;
	private float _attr续命;
	private float _attr凝脉;
	private float _initial灵机;
	private float _initial慧根;
	private float _initial续命;
	private float _initial凝脉;
	private float _initial伤害;
	private float _percentInitial灵机;
	private float _percentInitial慧根;
	private float _percentInitial续命;
	private float _percentInitial凝脉;
	private float _percentInitial伤害;
	private const float TabooPercentWeight = 0.5f;
	private const float TabooPercentCap = 12f;
	private Line2D _trail;
	private Line2D _flightTrail;
	private Label _tip;
	private string _tipText = "";
	private bool _tipFading;
	private float _tipFadeT;

	public bool IsPercent => _isPercent;
	public bool HasLegacy => _hasLegacy;
	public GlData.RuinLegacySnapshot Legacy => _legacy;
	public GlData.TabooLegacySnapshot TabooLegacy => _tabooLegacy;
	public float PercentInitial灵机 => _percentInitial灵机;
	public float PercentInitial慧根 => _percentInitial慧根;
	public float PercentInitial续命 => _percentInitial续命;
	public float PercentInitial凝脉 => _percentInitial凝脉;
	public float PercentInitial伤害 => _percentInitial伤害;
	public bool IsFalling => _active;
	public bool IsFlying => _flightActive;
	public OpportunityZone.机缘类型 Kind => _kind;
	public Vector2 BallPosition => _ballPos;
	public Vector2 BallGlobalPosition => _zone is not null ? _zone.GlobalPosition + Position + _ballPos : _ballPos;
	public float Attr灵机 => _attr灵机;
	public float Attr慧根 => _attr慧根;
	public float Attr续命 => _attr续命;
	public float Attr凝脉 => _attr凝脉;
	public float Attr伤害 => _secondary;
	public float Initial灵机 => _initial灵机;
	public float Initial慧根 => _initial慧根;
	public float Initial续命 => _initial续命;
	public float Initial凝脉 => _initial凝脉;
	public float Initial伤害 => _initial伤害;
	public double PrimaryValue => _kind switch {
		OpportunityZone.机缘类型.灵机 => _attr灵机,
		OpportunityZone.机缘类型.慧根 => _attr慧根,
		OpportunityZone.机缘类型.续命 => _attr续命,
		_ => _attr凝脉
	};
	public double SecondaryValue => _secondary;
	public string TipText => _tipText;
	public float TipFontSize => _tip?.GetThemeFontSize("font_size") ?? 0f;
	public Color BallColor => _isPercent ? OpportunityZone.RainbowColor(_time) : Colors.White;

	public override void _Ready() {
		_trail = GetNodeOrNull<Line2D>("Trail");
		_flightTrail = GetNodeOrNull<Line2D>("FlightTrail");
		_tip = GetNodeOrNull<Label>("Tip");
		if (_tip is not null) {
			_tip.AddThemeFontOverride("font", ThemeDB.FallbackFont);
			_tip.AddThemeFontSizeOverride("font_size", 16);
			_tip.AddThemeColorOverride("font_color", Colors.White);
			_tip.AddThemeColorOverride("font_outline_color", Colors.Black);
			_tip.AddThemeConstantOverride("outline_size", 10);
		}
	}

	/// <summary>由机缘发球区在实例化并加入场景树后调用，初始化一颗小球并开始下落。</summary>
	public void Start(OpportunityZone zone, OpportunityZone.BallRequest request) {
		_zone = zone;
		_isPercent = request.IsPercent;
		_hasLegacy = request.HasLegacy;
		_legacy = request.Legacy;
		_tabooLegacy = request.TabooLegacy;
		_time = 0f;
		_tipFading = false;
		_tipFadeT = 0f;
		if (_tip is not null) {
			_tip.Visible = false;
			_tip.Modulate = Colors.White;
			_tip.Text = "";
		}
		_tipText = "";
		Position = Vector2.Zero;
		_ballPos = new Vector2(OpportunityZone.GridWidth * 0.5f + (float)GD.RandRange(-16.0, 16.0), OpportunityZone.BallRadius + 2f);
		_ballVel = new Vector2((float)GD.RandRange(-45.0, 45.0), 70f);
		RollAttributes();
		_active = true;
		_flightActive = false;
		_flightT = 0f;
		if (_trail is not null) {
			_trail.ClearPoints();
			_trail.AddPoint(_ballPos);
		}
		UpdateTrailColor();
		QueueRedraw();
	}

	private void RollAttributes() {
		_attr灵机 = 0f;
		_attr慧根 = 0f;
		_attr续命 = 0f;
		_attr凝脉 = 0f;
		_secondary = 0f;
		_initial灵机 = 0f;
		_initial慧根 = 0f;
		_initial续命 = 0f;
		_initial凝脉 = 0f;
		_initial伤害 = 0f;
		_tipText = "";
		if (_isPercent) {
			RollPercentAttributes();
			_tipText = "";
			return;
		}
		float growthT = 0f;
		if (_hasLegacy) {
			GlData.RuinLegacySnapshot legacy = _legacy;
			growthT = Mathf.Clamp(legacy.Growth / 24f, 0f, 1f);
			double apt = Mathf.Max(legacy.Aptitude, 0.0);
			double cult = Mathf.Max(legacy.Cultivation, 0.0);
			double life = Mathf.Max(legacy.Life, 0.0);
			double dmg = Mathf.Max(legacy.Damage, 0.0);
			_initial灵机 = Snap1(Mathf.Max(cult * 0.5 + apt * 10.0 * (1.0 + growthT) + 20.0 * (1.0 + growthT), 10.0));
			_initial慧根 = Snap1(Mathf.Max(apt * 0.6 + 0.5 * (1.0 + growthT), 0.1));
			_initial续命 = Mathf.Max((float)(8.0 + (life / 100.0) * (1.0 + growthT) * 4.0), 8f);
			_initial凝脉 = Mathf.Max((float)Mathf.Ceil(life * 0.2 * (1.0 + growthT) + 20.0 * (1.0 + growthT)), 20f);
			_initial伤害 = Snap1(Mathf.Max(dmg * 0.2 * (1.0 + growthT), 0.5));
		} else {
			Main.GetOpportunityBaseline(out double avgCap, out double avgApt, out double avgDamage, out double currentYear);
			_initial灵机 = FormatNumber(Mathf.Max(avgCap * 0.25, 10.0));
			_initial慧根 = FormatNumber(Mathf.Max(avgApt * 0.5 + 0.5, 0.1));
			_initial续命 = (float)Mathf.Max(8.0 + currentYear * 0.5, 8.0);
			_initial凝脉 = (float)Mathf.Max(Mathf.CeilToInt((float)avgCap * 0.25f + 20f), 20f);
			_initial伤害 = FormatNumber(Mathf.Max(avgDamage * 0.2, 0.5));
			growthT = 0f;
		}
		double score灵机 = _initial灵机 / 30.0;
		double score慧根 = _initial慧根 / 1.0;
		double score续命 = _initial续命 / 10.0;
		double score凝脉 = _initial凝脉 / 40.0;
		OpportunityZone.机缘类型 kind;
		if (Mathf.Max(Mathf.Max(score灵机, score慧根), Mathf.Max(score续命, score凝脉)) <= 0.0001) {
			kind = (OpportunityZone.机缘类型)GD.RandRange(0, 3);
		} else if (score灵机 >= score慧根 && score灵机 >= score续命 && score灵机 >= score凝脉) {
			kind = OpportunityZone.机缘类型.灵机;
		} else if (score慧根 >= score续命 && score慧根 >= score凝脉) {
			kind = OpportunityZone.机缘类型.慧根;
		} else if (score续命 >= score凝脉) {
			kind = OpportunityZone.机缘类型.续命;
		} else {
			kind = OpportunityZone.机缘类型.凝脉;
		}
		_kind = kind;
		switch (kind) {
			case OpportunityZone.机缘类型.灵机:
				_attr灵机 = _initial灵机;
				break;
			case OpportunityZone.机缘类型.慧根:
				_attr慧根 = _initial慧根;
				break;
			case OpportunityZone.机缘类型.续命:
				_attr续命 = _initial续命;
				break;
			default:
				_attr凝脉 = _initial凝脉;
				_secondary = _initial伤害;
				break;
		}
	}

	/// <summary>
	/// 特殊（百分比）机缘球的初始属性：初始即拥有全部五类属性（灵机/慧根/续命/凝脉/伤害都非零），
	/// 并由陨落禁忌球的属性（资质/伤害/生命上限/生命/武圣境界）确定性换算初始百分比（无随机）。
	/// </summary>
	private void RollPercentAttributes() {
		_initial灵机 = _initial慧根 = _initial续命 = _initial凝脉 = _initial伤害 = 0f;
		_kind = (OpportunityZone.机缘类型)GD.RandRange(0, 3);
		double apt = _tabooLegacy.Aptitude;
		double dmg = _tabooLegacy.Damage;
		double hpCap = _tabooLegacy.LifeCap;
		double hp = _tabooLegacy.Life;
		int realm = _tabooLegacy.Realm;
		if (!double.IsFinite(apt) || apt <= 0.0) apt = 0.1;
		if (!double.IsFinite(dmg) || dmg <= 0.0) dmg = 1.0;
		if (!double.IsFinite(hpCap) || hpCap <= 0.0) hpCap = 100.0;
		if (!double.IsFinite(hp) || hp <= 0.0) hp = hpCap;
		int realmLevel = Mathf.Max(realm, 0);
		float tabooBoost = 1.0f + realmLevel * 0.10f;
		_percentInitial灵机 = ClampPercent(Percent灵机 + HPContrib(hpCap) * 1.25f * tabooBoost + AptContrib(apt) * 1.5f);
		_percentInitial慧根 = ClampPercent(Percent慧根 + AptContrib(apt) + DmgContrib(dmg) * 0.5f);
		_percentInitial续命 = ClampPercent(Percent续命 + HPContrib(hpCap) * 0.75f + (float)(hp / hpCap) * 2.0f);
		_percentInitial凝脉 = ClampPercent(Percent凝脉 + HPContrib(hpCap) + DmgContrib(dmg) * 1.5f * tabooBoost);
		_percentInitial伤害 = ClampPercent(Percent伤害 + DmgContrib(dmg) * tabooBoost);
		_attr灵机 = _percentInitial灵机;
		_attr慧根 = _percentInitial慧根;
		_attr续命 = _percentInitial续命;
		_attr凝脉 = _percentInitial凝脉;
		_secondary = _percentInitial伤害;
	}

	private static float ClampPercent(float value) {
		if (!float.IsFinite(value)) return 1f;
		return Mathf.Clamp(Mathf.Round(value * 10f) / 10f, 1f, TabooPercentCap);
	}

	private static float HPContrib(double hpCap) {
		return (float)Mathf.Min(Mathf.Max((hpCap - 100.0) / 400.0, 0.0), 8.0) * TabooPercentWeight;
	}

	private static float AptContrib(double aptitude) {
		return (float)Mathf.Min(Mathf.Log(1.0 + aptitude * 0.25) * 2.0, 6.0) * TabooPercentWeight;
	}

	private static float DmgContrib(double damage) {
		return (float)Mathf.Min(Mathf.Max((damage - 1.0) * 0.5, 0.0), 6.0) * TabooPercentWeight;
	}

	/// <summary>落入属性格：把该格对应的属性叠加到小球上（方案1按初始值的固定线性百分比，方案2按百分比幅度）。</summary>
	private void AccumulateAttribute(OpportunityZone.机缘类型 kind) {
		if (_isPercent) {
			switch (kind) {
				case OpportunityZone.机缘类型.灵机:
					_attr灵机 += Percent灵机;
					break;
				case OpportunityZone.机缘类型.慧根:
					_attr慧根 += Percent慧根;
					break;
				case OpportunityZone.机缘类型.续命:
					_attr续命 += Percent续命;
					break;
				default:
					_attr凝脉 += Percent凝脉;
					_secondary += Percent伤害;
					break;
			}
			_kind = kind;
			_tipText = "";
			return;
		}
		switch (kind) {
			case OpportunityZone.机缘类型.灵机:
				_attr灵机 += _initial灵机 * CellInitialPercent;
				break;
			case OpportunityZone.机缘类型.慧根:
				_attr慧根 += _initial慧根 * CellInitialPercent;
				break;
			case OpportunityZone.机缘类型.续命:
				_attr续命 += _initial续命 * CellInitialPercent;
				break;
			default:
				_attr凝脉 += _initial凝脉 * CellInitialPercent;
				_secondary += _initial伤害 * CellInitialPercent;
				break;
		}
		_kind = kind;
		_tipText = "";
	}

	private static float Snap1(double value) {
		return (float)Mathf.Snapped(Mathf.Max(value, 0.0), 0.1);
	}

	private static float FormatNumber(double value) {
		return (float)Mathf.Snapped(Mathf.Max(value, 0.1), 0.1);
	}

	public override void _Process(double delta) {
		double dt = Math.Min(delta, 0.05);
		if (dt <= 0.0 || _zone is null) return;
		_time += (float)dt;
		if (_flightActive) {
			UpdateFlight((float)dt);
		} else if (_active) {
			StepBall((float)dt);
			if (_active && _trail is not null) {
				_trail.AddPoint(_ballPos);
				while (_trail.GetPointCount() > OpportunityZone.TrailMaxPoints) _trail.RemovePoint(0);
			}
		}
		UpdateTrailColor();
		UpdateTip((float)dt);
		QueueRedraw();
	}

	private void StepBall(float dt) {
		float remaining = dt;
		int guard = 0;
		while (remaining > 1e-4f && guard++ < 120) {
			float step = Mathf.Min(remaining, 1f / 240f);
			remaining -= step;
			_ballVel.Y += OpportunityZone.Gravity * step;
			if (_ballVel.Length() > OpportunityZone.MaxSpeed) _ballVel = _ballVel.Normalized() * OpportunityZone.MaxSpeed;
			Vector2 next = _ballPos + _ballVel * step;

			if (next.X < OpportunityZone.BallRadius) {
				next.X = OpportunityZone.BallRadius;
				_ballVel.X = Mathf.Abs(_ballVel.X) * OpportunityZone.Restitution;
			} else if (next.X > OpportunityZone.GridWidth - OpportunityZone.BallRadius) {
				next.X = OpportunityZone.GridWidth - OpportunityZone.BallRadius;
				_ballVel.X = -Mathf.Abs(_ballVel.X) * OpportunityZone.Restitution;
			}

			// 与面板同帧渲染一致的旋转方块阵列（每个方块独立旋转）。
			float pitchX = OpportunityZone.GridWidth / OpportunityZone.PaddleCols;
			float pitchY = OpportunityZone.GridHeight / OpportunityZone.PaddleRows;
			float zoneTime = _zone.Time;
			for (int bi = 0; bi < OpportunityZone.PaddleCount; bi++) {
				int bx = bi % OpportunityZone.PaddleCols;
				int by = bi / OpportunityZone.PaddleCols;
				Vector2 blockCenter = new((bx + 0.5f) * pitchX, (by + 0.5f) * pitchY);
				float spin = OpportunityZone.PaddleSpinSpeedAt(bi);
				float angle = OpportunityZone.PaddlePhaseAt(bi) + zoneTime * spin;
				Vector2 local = (next - blockCenter).Rotated(-angle);
				float half = OpportunityZone.PaddleBlockHalf;
				Vector2 closest = new(Mathf.Clamp(local.X, -half, half), Mathf.Clamp(local.Y, -half, half));
				Vector2 deltaLocal = local - closest;
				float distSq = deltaLocal.LengthSquared();
				if (distSq >= OpportunityZone.BallRadius * OpportunityZone.BallRadius) continue;
				Vector2 normalLocal;
				float penetration;
				if (distSq > 1e-6f) {
					float dist = Mathf.Sqrt(distSq);
					normalLocal = deltaLocal / dist;
					penetration = OpportunityZone.BallRadius - dist;
				} else {
					float dx = half - Mathf.Abs(local.X);
					float dy = half - Mathf.Abs(local.Y);
					if (dx < dy) {
						normalLocal = new Vector2(local.X >= 0 ? 1f : -1f, 0f);
						penetration = dx + OpportunityZone.BallRadius;
					} else {
						normalLocal = new Vector2(0f, local.Y >= 0 ? 1f : -1f);
						penetration = dy + OpportunityZone.BallRadius;
					}
				}
				Vector2 normal = normalLocal.Rotated(angle);
				next += normal * (penetration + 0.01f);
				Vector2 r = next - blockCenter;
				Vector2 surface = new Vector2(-r.Y, r.X) * (spin * 0.28f);
				Vector2 rel = _ballVel - surface;
				float vn = rel.Dot(normal);
				if (vn < 0f) rel -= normal * (vn * (1f + OpportunityZone.Restitution));
				_ballVel = (rel + surface).LimitLength(OpportunityZone.MaxSpeed);
				if (_ballVel.Y > -60f && normal.Y < -0.3f) {
					_ballVel.Y = -110f - (float)GD.RandRange(0.0, 60.0);
				}
				break;
			}

			_ballPos = next;
			if (_ballPos.Y + OpportunityZone.BallRadius >= OpportunityZone.GridHeight + OpportunityZone.BandGap) {
				_ballPos.Y = OpportunityZone.BandTopY;
				ResolveLandingContact();
				return;
			}
			if (_ballPos.Y <= OpportunityZone.BallRadius && _ballVel.Y < 0f) {
				_ballPos.Y = OpportunityZone.BallRadius;
				_ballVel.Y = -_ballVel.Y * 0.55f;
			}
		}
	}

	/// <summary>小球下缘接触条带（格子）的瞬间：按此刻球心 X 采样滚动条带（与面板同帧绘制一致），立即判定。</summary>
	private void ResolveLandingContact() {
		float landingX = _zone.ResolveLandingX(_ballPos.X);
		_ballPos.X = landingX;
		OpportunityZone.SegmentSample sample = _zone.SampleAt(landingX);
		Color ballColor = BallColor;
		_zone.NotifyBallLanded(this, sample, landingX, ballColor);
		if (sample.IsBirth) {
			if (_tip is not null && _tip.Visible) {
				_tipFading = true;
				_tipFadeT = 0f;
			}
			_active = false;
			if (_trail is not null) _trail.ClearPoints();
			BeginFlight();
			return;
		}
		AccumulateAttribute(sample.Kind);
		_ballPos = new Vector2(OpportunityZone.GridWidth * 0.5f + (float)GD.RandRange(-16.0, 16.0), OpportunityZone.BallRadius + 2f);
		_ballVel = new Vector2((float)GD.RandRange(-45.0, 45.0), 70f);
		if (_trail is not null) {
			_trail.ClearPoints();
			_trail.AddPoint(_ballPos);
		}
	}

	private void BeginFlight() {
		_flightActive = true;
		_flightT = 0f;
		_flightStartScreen = GlobalPosition + _ballPos;
		_flightScreenPos = _flightStartScreen;
		_flightLocalPos = _ballPos;
		if (_flightTrail is not null) {
			Color c = BallColor;
			_flightTrail.DefaultColor = new Color(c.R, c.G, c.B, 0.9f);
			_flightTrail.ClearPoints();
		}
	}

	private void UpdateFlight(float dt) {
		_flightT += dt / OpportunityZone.FlightDuration;
		float t = Mathf.Clamp(_flightT, 0f, 1f);
		float eased = t * t * (3f - 2f * t);
		Vector2 targetScreen = _zone.GetOpportunityPointScreenPosition();
		_flightScreenPos = _flightStartScreen.Lerp(targetScreen, eased);
		_flightLocalPos = _flightScreenPos - GlobalPosition;
		if (_flightTrail is not null) {
			_flightTrail.AddPoint(_flightLocalPos);
			while (_flightTrail.GetPointCount() > OpportunityZone.TrailMaxPoints) _flightTrail.RemovePoint(0);
		}
		if (t >= 1f) {
			_flightActive = false;
			if (_flightTrail is not null) _flightTrail.ClearPoints();
			Main.SpawnOpportunityResource(Main.GetOpportunityPointPosition(), _attr灵机, _attr慧根, _attr续命, _attr凝脉, _secondary, _isPercent);
			_zone?.NotifyBallFinished(this);
			QueueFree();
		}
	}

	private void UpdateTrailColor() {
		if (_isPercent) {
			Color rainbow = OpportunityZone.RainbowColor(_time);
			Color c = new(rainbow.R, rainbow.G, rainbow.B, 0.9f);
			if (_trail is not null) _trail.DefaultColor = c;
			if (_flightTrail is not null) _flightTrail.DefaultColor = c;
		} else {
			var c = new Color(1f, 1f, 1f, 0.9f);
			if (_trail is not null) _trail.DefaultColor = c;
			if (_flightTrail is not null) _flightTrail.DefaultColor = c;
		}
	}

	/// <summary>常驻 Tip：与中心战场小球属性提示一致（16号/黑 outline 10），位于小球正上方，显示小球累计的机缘属性。</summary>
	private void UpdateTip(float dt) {
		if (_tip is null) return;
		if (_tipFading) {
			_tipFadeT += dt / TipFadeDuration;
			float fade = Mathf.Clamp(1f - _tipFadeT, 0f, 1f);
			if (fade <= 0f) {
				_tipFading = false;
				_tipFadeT = 0f;
				_tip.Visible = false;
				_tip.Modulate = Colors.White;
				_tipText = "";
			} else {
				_tip.Modulate = new Color(1f, 1f, 1f, fade);
			}
			return;
		}
		if (!_active && !_flightActive) {
			if (_tip.Visible) _tip.Visible = false;
			if (_tipText.Length != 0) _tipText = "";
			return;
		}
		if (_flightActive) {
			if (_tip.Visible) _tip.Visible = false;
			return;
		}
		Vector2 anchor = _ballPos;
		string text = BuildTipText();
		if (!_tip.Visible) _tip.Visible = true;
		if (_isPercent) {
			_tip.AddThemeColorOverride("font_color", OpportunityZone.RainbowColor(_time));
		} else if (_tip.GetThemeColor("font_color") != Colors.White) {
			_tip.AddThemeColorOverride("font_color", Colors.White);
		}
		if (_tipText != text) {
			_tipText = text;
			_tip.Text = text;
		}
		Vector2 minSize = _tip.GetCombinedMinimumSize();
		float width = Mathf.Min(Mathf.Max(TipBoxWidth, minSize.X + 8f), OpportunityZone.GridWidth - 4f);
		float height = Mathf.Max(TipBoxHeight, minSize.Y);
		if (Mathf.Abs(_tip.Size.X - width) > 0.01f || Mathf.Abs(_tip.Size.Y - height) > 0.01f) {
			_tip.Size = new Vector2(width, height);
		}
		float x = anchor.X - width * 0.5f;
		if (x < 2f) x = 2f;
		if (x > OpportunityZone.GridWidth - 2f - width) x = OpportunityZone.GridWidth - 2f - width;
		float y = anchor.Y - OpportunityZone.BallRadius - 5f - height;
		if (y < 2f) y = 2f;
		_tip.Position = new Vector2(x, y);
	}

	private string BuildTipText() {
		var parts = new List<string>(5);
		if (_isPercent) {
			if (_attr灵机 > 0f) parts.Add($"修为 +{_attr灵机:F0}%");
			if (_attr慧根 > 0f) parts.Add($"资质 +{_attr慧根:F0}%");
			if (_attr续命 > 0f) parts.Add($"寿命 +{_attr续命:F0}%");
			if (_attr凝脉 > 0f) parts.Add($"生命上限 +{_attr凝脉:F0}%");
			if (_secondary > 0f) parts.Add($"伤害 +{_secondary:F0}%");
		} else {
			if (_attr灵机 > 0f) parts.Add($"修为 +{_attr灵机:F1}");
			if (_attr慧根 > 0f) parts.Add($"资质 +{_attr慧根:F1}");
			if (_attr续命 > 0f) parts.Add($"寿命 +{_attr续命:F0}");
			if (_attr凝脉 > 0f) parts.Add($"生命上限 +{_attr凝脉:F0}");
			if (_secondary > 0f) parts.Add($"伤害 +{_secondary:F1}");
		}
		if (parts.Count == 0) return _isPercent ? "百分比机缘…" : "探索机缘…";
		if (parts.Count == 1) return parts[0];
		// 竖直排列：每条属性单独一行。
		return string.Join("\n", parts);
	}

	private void DrawBall(Vector2 p, Color c) {
		DrawCircle(p, OpportunityZone.BallRadius + 4f, new Color(c.R, c.G, c.B, 0.16f));
		DrawCircle(p, OpportunityZone.BallRadius, c);
		DrawCircle(p + new Vector2(-2.2f, -2.2f), OpportunityZone.BallRadius * 0.35f, new Color(1f, 1f, 1f, 0.95f));
	}

	public override void _Draw() {
		if (_active) DrawBall(_ballPos, BallColor);
		if (_flightActive) DrawBall(_flightLocalPos, BallColor);
	}
}
