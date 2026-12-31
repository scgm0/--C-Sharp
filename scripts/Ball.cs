using System;
using System.Collections.Generic;
using System.ComponentModel;
using Godot;

namespace 球武道.scripts;

public partial class Ball : RigidBody2D {
	[Signal]
	public delegate void 死亡事件EventHandler(string 死因);

	[Signal]
	public delegate void 属性事件EventHandler(设定.属性名 name, double num);

	[Signal]
	public delegate void 攻击事件EventHandler(Ball ball, Ball dBall);

	private static readonly StringName FillRatioProp = "fill_ratio";
	private static readonly StringName FontSizeProp = "font_size";
	private static readonly StringName FontColorProp = "font_color";
	private static readonly StringName FontOutlineColorProp = "font_outline_color";
	private static readonly StringName SleepingProp = "sleeping";
	private static readonly StringName FreezeProp = "freeze";
	private static readonly StringName DisabledProp = "disabled";
	private static readonly StringName GlowFxTimeParam = "fx_time";
	private static readonly StringName GlowHitStartParam = "hit_start";
	private static readonly Dictionary<string, Theme> TipThemes = new(4);
	private static readonly string[] RealmNames = Enum.GetNames<设定.境界>();
	private static ShaderMaterial _glowMaterial;
	private static QuadMesh _glowQuad;
	private static float _tipClock;
	private const float GlowQuadSize = 84f;
	private const int TipFontSize = 16;
	private const int TipOutlineSize = 10;
	private const float TipBoxLeft = -80f;
	private const float TipBoxWidth = 160f;
	private const float TipBoxHeight = 26f;
	private const float TipHoldTime = 1.5f;
	private const float TipFadeTime = 1.0f;
	private const float TipCountTime = 0.35f;
	private const float TipPushSpeed = 260f;
	private const float TipStackStep = 21f;
	private const float TipGainBaseY = -76f;
	private const float TipLossBaseY = 54f;
	private const float TipBadgeGap = 4f;
	private const int MaxTipsPerDirection = 5;

	private Theme _tipTheme;
	private readonly Queue<TipEntry> _tipUpPool = new(8);
	private readonly Queue<TipEntry> _tipDownPool = new(8);
	private readonly List<TipEntry> _tipsUp = new(4);
	private readonly List<TipEntry> _tipsDown = new(4);

	private sealed class TipEntry {
		public Label Label;
		public 设定.属性名 Attribute;
		public bool Loss;
		public double TargetValue;
		public double DisplayValue;
		public double AnimFrom;
		public float AnimTime;
		public float HoldRemaining;
		public float FadeRemaining;
		public float CurrentY;
		public float TargetY;
		public bool Fading;
		public string LastText = "";
	}
	// 一名武者可能先后成为多个境界的首位突破者（开道者）；死亡公告中按境界顺序合并展示。
	private readonly List<string> _founderRealms = [with(capacity: 4)];
	private BallBadge _badge;
	private Label _realmLabel;
	private Label _ageLabel;
	private Label _nameLabel;
	private MeshInstance2D _glow;
	private MeshInstance2D _cultivationNode;
	private ShaderMaterial _cultivationMaterial;
	private CollisionShape2D _collisionShape;
	private string _ageText = "";
	private string _colorHtml = "";
	private bool _inheritedCreated;
	private bool _born;
	private int _lastSparYear = -1;
	private int _lastGuidedYear = -1;
	private 设定.属性值 _tabooInherit;
	private bool _hasTabooInherit;
	private bool _breakingThrough;
	private int _realmStyle = -1;
	private float _cultivationFill = -1f;

	[Export] public int 累计修为;
	[Export] public string 名字;
	[Export] public string 身份;
	[Export] public int 修为上限 = 120;
	public bool 已死;
	public int Generation { get; private set; } = 1;
	/// <summary>禁地圆满化形出的灰色禁忌之球：无寿命、无修为、境界显示「禁忌」、与所有阵营（包括其他无）为敌。</summary>
	public bool 禁忌 { get; private set; }
	[Export] public double 资质 = 0.1;
	public double 攻击 = 1.0;

	public int 击杀数 {
		get => field;
		set {
			field = value;
			if (field <= 0) return;
			if (禁忌) {
				// 禁忌之球没有寿命与修为，不会承受寿元/修为惩罚；攻击成长改为温和的确定性增量。
				if (field % 10 == 0) 应用属性(设定.属性名.攻击, 0.2);
				return;
			}
			if (field % 5 == 0) {
				应用属性(设定.属性名.修为上限, Mathf.CeilToInt(修为上限 * 0.1));
			}

			if (field % 10 != 0) return;
			应用属性(设定.属性名.寿命, -Mathf.CeilToInt(寿命 * 0.1));
			if (已死) return;
			应用属性(设定.属性名.修为, -修为 * 0.1);
			应用属性(设定.属性名.攻击, 0.1 * field * (1.0 + (int)境界 * 0.1));
		}
	}

	public MeshInstance2D Body;
	public Color BodyColor { get; private set; } = Colors.White;
	public string RealmName { get; private set; } = "武徒";
	public bool 开道者 { get; private set; }
	private int _leaderMask;
	private static CanvasItemMaterial _particleAddMaterial;
	public bool AnnouncementDimmed { get; private set; }
	private static readonly Color AnnouncementDimColor = new(0.62f, 0.64f, 0.70f, 0.82f);

	/// <summary>公告高亮期间压低非目标球的视觉权重，不改动阵营色本身。</summary>
	public void SetAnnouncementDim(bool dim) {
		if (AnnouncementDimmed == dim) return;
		AnnouncementDimmed = dim;
		Modulate = dim ? AnnouncementDimColor : Colors.White;
	}

	public AnnouncementSubjectSnapshot CreateAnnouncementSubject(AnnouncementRole role = AnnouncementRole.Subject) {
		return new AnnouncementSubjectSnapshot {
			InstanceId = GetInstanceId(),
			Generation = Generation,
			Name = 名字 ?? "",
			RealmName = RealmName,
			FactionColor = BodyColor,
			Role = role,
			SnapshotPosition = GlobalPosition,
			IsBuilding = false
		};
	}

	[Export]
	public 设定.境界 境界 {
		get => field;
		set {
			int realm = (int)value;
			if ((uint)realm >= (uint)RealmNames.Length) {
				throw new InvalidEnumArgumentException(nameof(value));
			}

			field = value;
			if (realm == _realmStyle) return;
			_realmStyle = realm;
			RealmName = RealmNames[realm];
			Mass = 1 + realm;
			GravityScale = (float)(1.0 - realm * 0.2);
			EnsureVisualNodes();
			_realmLabel.Text = RealmName;
			_realmLabel.AddThemeFontSizeOverride(FontSizeProp, 16 + realm * 2);
			float tone = (float)(realm / 10.0);
			_realmLabel.AddThemeColorOverride(FontOutlineColorProp, new Color(tone, tone, tone));
			_realmLabel.AddThemeColorOverride(FontColorProp, Colors.White);
			if (_glow is not null) {
				_glow.Scale = Vector2.One * (1.0f + realm * 0.03f);
			}
			_badge?.ForceRefresh();
			OnBadgeLayoutChanged();
		}
	}

	[Export]
	public double 修为 {
		get => field;
		set {
			if (禁忌) {
				field = 0.0;
				return;
			}
			field = Mathf.Snapped(value, 0.1);
			EnsureVisualNodes();
			float fill = 修为上限 > 0 ? (float)(field / 修为上限) : 0f;
			if (Math.Abs(fill - _cultivationFill) >= 0.002f) {
				_cultivationFill = fill;
				_cultivationMaterial.SetShaderParameter(FillRatioProp, fill);
			}
			if (field > 修为上限 && !_breakingThrough) {
				突破();
			}
		}
	}

	public double 总修为 { get => 累计修为 + 修为; }

	public int 寿命 {
		get => field;
		set {
			if (禁忌) return;
			field = value;
			UpdateAgeLabel();
			if (年龄 < field) return;
			if (已死 || _inheritedCreated) return;
			_inheritedCreated = true;
			死("寿尽而亡", DeathFxStyle.OldAge);
			CreateInheritance(true);
		}
	} = 80;

	public int 年龄 {
		get => field;
		set {
			if (禁忌) return;
			field = value;
			UpdateAgeLabel();
			if (field < 寿命) return;
			if (已死 || _inheritedCreated) return;
			_inheritedCreated = true;
			死("寿尽而亡", DeathFxStyle.OldAge);
			CreateInheritance(false);
		}
	}

	public int 生命上限 {
		get => field;
		set {
			field = value;
		}
	} = 100;

	public int 生命 {
		get => field;
		set {
			field = Mathf.Max(0, Mathf.Min(value, 生命上限));
			UpdateAgeLabel();
		}
	} = 100;

	private void EnsureVisualNodes() {
		if (_realmLabel is not null) return;
		_realmLabel = GetNode<Label>("%境界");
		_ageLabel = GetNode<Label>("%年龄");
		_nameLabel = GetNode<Label>("%名字");
		_cultivationNode = GetNode<MeshInstance2D>("%修为");
		_cultivationMaterial = (ShaderMaterial)_cultivationNode.Material;
	}

	private void UpdateAgeLabel() {
		EnsureVisualNodes();
		string text = 禁忌 ? $"生命 {生命}" : $"{GlData.GetAgeGroup(年龄, 寿命)}·{生命}";
		if (text == _ageText) return;
		_ageText = text;
		_ageLabel.Text = text;
	}

	private string ColorHtml {
		get {
			if (_colorHtml.Length == 0) {
				_colorHtml = BodyColor.ToHtml();
			}
			return _colorHtml;
		}
	}

	/// <summary>禁忌之球公告/日志中展示的属性摘要（禁忌无寿命与修为）。</summary>
	public string FormatTabooAttributes() {
		return $"生命【{生命}/{生命上限}】资质【{资质:F1}】攻击【{攻击:F1}】";
	}

	/// <summary>普通武者小球公告/日志中展示的属性摘要。</summary>
	public string FormatAttributes() {
		return $"寿命【{年龄}/{寿命}】生命【{生命}/{生命上限}】修为【{修为:F1}/{修为上限}】资质【{资质:F1}】攻击【{攻击:F1}】";
	}

	public override void _Ready() {
		Body = GetNode<MeshInstance2D>("Body");
		BodyColor = 设定.阵营.TryGetValue(身份 ?? "", out var bodyColor) ? bodyColor : 设定.阵营[设定.禁忌阵营];
		Body.Modulate = BodyColor;
		_colorHtml = BodyColor.ToHtml();
		CreateGlow();
		EnsureVisualNodes();
		UpdateAgeLabel();
		if (禁忌) ApplyTabooVisuals();
		_nameLabel.Text = 名字;
		Name = 名字;
		_collisionShape = GetNode<CollisionShape2D>("CollisionShape2D");
		_tipTheme = GetTipTheme(身份, BodyColor);
		BodyEntered += OnBodyEntered;
		SetPhysicsProcess(false);
	}

	public override void _ExitTree() {
		ClearPendingTips();
		_tipUpPool.Clear();
		_tipDownPool.Clear();
		GlData.UnregisterBall(this);
	}

	private void CreateGlow() {
		if (_glow is not null) return;
		_glow = Body?.GetNodeOrNull<MeshInstance2D>("Glow");
		if (_glow is not null) {
			// 场景中的 Glow 材质是每球独立 sub_resource；所有球必须共享同一个 ShaderMaterial，
			// 才能让 TickTips 每帧更新的 fx_time（材质 uniform）对所有球生效。
			// 否则只有一颗球材质时钟前进，其余球 fx_time 恒为 0，PlayGlowPulse 写入的
			// hit_start（instance uniform，正值）会让 hit 恒为 1，光晕永久高亮。
			_glowMaterial ??= _glow.Material as ShaderMaterial;
			if (_glowMaterial is not null) _glow.Material = _glowMaterial;
			_glow.Scale = Vector2.One * (1.0f + (int)境界 * 0.03f);
			return;
		}
		_glowQuad ??= new QuadMesh {
			Size = new Vector2(GlowQuadSize, GlowQuadSize),
			FlipFaces = true
		};
		_glowMaterial ??= new ShaderMaterial {
			Shader = GD.Load<Shader>("res://assets/glow.gdshader")
		};
		_glow = new MeshInstance2D {
			Name = "Glow",
			Mesh = _glowQuad,
			Material = _glowMaterial,
			ShowBehindParent = true,
			ZIndex = -2,
			ZAsRelative = true
		};
		Body.AddChild(_glow);
		_glow.Scale = Vector2.One * (1.0f + (int)境界 * 0.03f);
	}

	public void PlayGlowPulse() {
		_glow?.SetInstanceShaderParameter(GlowHitStartParam, _tipClock);
	}

	/// <summary>
	/// 标记为禁忌之球（可在入树前安全调用）：归入「无」阵营，禁用修为。节点外观与继承属性在 ApplyTabooAfterReady 中完成。
	/// </summary>
	public void ConfigureTaboo(设定.属性值 inherit) {
		禁忌 = true;
		身份 = 设定.禁忌阵营;
		_tabooInherit = inherit;
		_hasTabooInherit = true;
		修为上限 = 0;
		修为 = 0.0;
		累计修为 = 0;
		开道者 = false;
		_leaderMask = 0;
		if (_badge is not null) _badge.SetState(false, 0);
	}

	private void ApplyTabooVisuals() {
		EnsureVisualNodes();
		if (_realmLabel is not null) {
			_realmLabel.Text = 设定.禁忌境界名;
			_realmLabel.AddThemeFontSizeOverride(FontSizeProp, 20);
			_realmLabel.AddThemeColorOverride(FontOutlineColorProp, new Color(0.10f, 0.11f, 0.14f));
			_realmLabel.AddThemeColorOverride(FontColorProp, new Color(0.90f, 0.92f, 0.96f));
		}
		if (_cultivationNode is not null) _cultivationNode.Visible = false;
		_ageLabel ??= GetNode<Label>("%年龄");
		_ageLabel.Visible = true;
		_ageText = $"生命 {生命}";
		_ageLabel.Text = _ageText;
		if (_glow is not null) {
			_glow.Scale = Vector2.One * 1.25f;
			_glow.Modulate = new Color(0.78f, 0.82f, 0.92f, 1f);
		}
		if (Body is not null) Body.Modulate = BodyColor;
	}

	/// <summary>入树并完成 _Ready 后应用禁忌球的完整外观与继承属性（由 Main.SpawnTaboo 通过 Ready 回调或立即调用）。</summary>
	public void ApplyTabooAfterReady() {
		if (!禁忌) return;
		EnsureVisualNodes();
		Body ??= GetNode<MeshInstance2D>("Body");
		BodyColor = 设定.阵营[设定.禁忌阵营];
		_colorHtml = BodyColor.ToHtml();
		if (Body is not null) Body.Modulate = BodyColor;
		if (_hasTabooInherit) {
			var inherit = _tabooInherit;
			double apt = inherit.资质 is double a && double.IsFinite(a) ? a : 0.1;
			double dmg = inherit.攻击 is double d && double.IsFinite(d) ? d : 1.0;
			double life = inherit.生命 is double l && double.IsFinite(l) ? l : 0.0;
			// 内部境界用于沿用武圣级战力系数；显示层随后覆盖为「禁忌」。
			// 属性继承禁地遗泽并乘 1.2 倍回调（不再添加硬上限；极端大数值仍可由长局中的累加成长自然产生，不引入随机暴击）。
			境界 = 设定.境界.武圣;
			RealmName = 设定.禁忌境界名;
			资质 = Mathf.Max(apt * 1.2, 0.1);
			攻击 = Mathf.Max(dmg * 1.2, 1.0);
			int hp = Mathf.Max(100, Mathf.CeilToInt(life * 1.2 + 80.0));
			生命上限 = hp;
			生命 = hp;
			_tipTheme = GetTipTheme(身份, BodyColor);
		}
		UpdateAgeLabel();
		ApplyTabooVisuals();
	}

	private void UpdateBadge() {
		if (_badge is null) {
			_badge = GetNodeOrNull<BallBadge>("SpecialBadge");
		}
		if (!开道者 && _leaderMask == 0) {
			_badge?.SetState(false, 0);
		} else {
			if (_badge is null) {
				_badge = new BallBadge {
					Name = "SpecialBadge",
					ZIndex = 11
				};
			}
			if (_badge.GetParent() is null) {
				AddChild(_badge);
			}
			_badge.SetState(开道者, _leaderMask);
		}
	}

	/// <summary>决斗场展示/入场期间暂时隐藏榜首身份牌，避免经典卡片/展示布局被遮挡。</summary>
	public void HideLeaderBadges() {
		_badge?.SetState(false, 0);
	}

	/// <summary>展示结束后恢复身份牌显示（由 Main/Main 榜单刷新逻辑重新写入）。</summary>
	public void RestoreLeaderBadgesAfterShowcase() {
		UpdateBadge();
	}

	/// <summary>由 Main 在榜单刷新后设置榜首标识位（1=境界，2=杀戮，4=资质）。禁忌之球不参与榜单与身份牌。</summary>
	public void SetLeaderBadges(int mask) {
		if (禁忌) mask = 0;
		if (_leaderMask == mask) return;
		_leaderMask = mask;
		UpdateBadge();
	}

	/// <summary>境界标签相对球心的顶部坐标，供下方/上方身份牌定位。</summary>
	public float GetRealmLabelTopLocal() {
		return _realmLabel is not null ? _realmLabel.Position.Y : -50f;
	}

	/// <summary>身份牌显示、隐藏或上下翻面时重排属性提示，避免遮挡。</summary>
	public void OnBadgeLayoutChanged() {
		if (_tipsUp.Count == 0 && _tipsDown.Count == 0) return;
		RelayoutTips(false);
		RelayoutTips(true);
		SetPhysicsProcess(true);
	}

	private void HitFeedback(Ball 敌人) {
		var contact = (GlobalPosition + 敌人.GlobalPosition) * 0.5f;
		var color = BodyColor.Lerp(敌人.BodyColor, 0.5f).Lightened(0.2f);
		VisualFx.Hit(contact, color);
		PlayGlowPulse();
		敌人.PlayGlowPulse();
	}

	private bool IsCombatReady => !已死 && GodotObject.IsInstanceValid(this) && IsInsideTree();

	private void OnBodyEntered(Node body) {
		if (!IsCombatReady || body is not Ball 敌人 || !敌人.IsCombatReady) return;
		// 「无」阵营（禁忌之球）与所有阵营为敌，包括其他「无」；四色同阵营互不攻击，但会切磋/指导。
		// 决斗场中禁用切磋与指导：同阵营碰撞只保留物理弹开，不产生任何修为/生命变化。
		if (身份 == 敌人.身份 && 身份 != 设定.禁忌阵营) {
			if (!GlData.DuelActive) FriendlyEncounter(敌人);
			return;
		}
		var 速度 = LinearVelocity.Length() * (1.0 + Mass * 0.2);
		var 敌速 = 敌人.LinearVelocity.Length() * (1.0 + 敌人.Mass * 0.2);
		if (速度 > 敌速) {
			HitFeedback(敌人);
			发动攻击(敌人);
			敌人.发动攻击(this);
			return;
		}

		if (速度.Equals(敌速) && (int)境界 > (int)敌人.境界) {
			HitFeedback(敌人);
			发动攻击(敌人);
			敌人.发动攻击(this);
			return;
		}

		if (速度.Equals(敌速) && (int)境界 == (int)敌人.境界) {
			HitFeedback(敌人);
			发动攻击(敌人);
		}
	}

	/// <summary>
	/// 同阵营（四色相同）碰撞：同境界为「切磋」，境界不同由高境界者「指导」低境界者。
	/// 节流：每颗球每年至多切磋一次；每名受教者每年至多受教一次（指导者每次成功指导均有收益）。
	/// 收益全为确定性公式，不掷随机数；不扣血、不造成伤害。切磋双方与指导者只增长修为，不增长生命或资质；仅受教者额外恢复少量生命。
	/// </summary>
	private void FriendlyEncounter(Ball 敌人) {
		if (GlData.DuelActive) return;
		int myRealm = (int)境界;
		int enemyRealm = (int)敌人.境界;
		if (myRealm == enemyRealm) {
			TrySpar(敌人);
			return;
		}
		if (myRealm > enemyRealm) {
			TryCoach(敌人);
		} else {
			敌人.TryCoach(this);
		}
	}

	private static double SafeGain(double value) {
		if (!double.IsFinite(value)) return 0.1;
		return Mathf.Snapped(Mathf.Max(value, 0.1), 0.1);
	}

	private double SparCultivationGain() {
		return SafeGain(修为上限 * 0.01 + 资质 * 0.5);
	}

	/// <summary>恢复少量生命（只在实际未满血时应用），返回是否生效。</summary>
	private bool RestoreLife(Ball target, double fraction, int minimum = 1) {
		if (!target.IsCombatReady) return false;
		int missing = target.生命上限 - target.生命;
		if (missing <= 0) return false;
		int gain = Mathf.Max(Mathf.CeilToInt(target.生命上限 * fraction), minimum);
		gain = Mathf.Min(gain, missing);
		if (gain <= 0) return false;
		target.应用属性(设定.属性名.生命, gain);
		return true;
	}

	/// <summary>同境界切磋：双方各获少量修为（不增长生命/资质），双方共享每年一次的切磋节流。</summary>
	private void TrySpar(Ball 敌人) {
		if (!IsCombatReady || !敌人.IsCombatReady) return;
		if (禁忌 || 敌人.禁忌) return;
		int year = GlData.当前年;
		if (_lastSparYear == year || 敌人._lastSparYear == year) return;
		_lastSparYear = year;
		敌人._lastSparYear = year;

		double selfCult = SparCultivationGain();
		double otherCult = 敌人.SparCultivationGain();

		var contact = (GlobalPosition + 敌人.GlobalPosition) * 0.5f;
		VisualFx.Friendly(contact, BodyColor, false);
		PlayGlowPulse();
		敌人.PlayGlowPulse();

		应用属性(设定.属性名.修为, selfCult);
		if (IsCombatReady) 敌人.应用属性(设定.属性名.修为, otherCult);
	}

	/// <summary>境界不同：由高境界者（this，指导者）指导低境界者（受教者）。境界差越大，受教者收获越多、指导者收获越小。</summary>
	private void TryCoach(Ball 受教者) {
		if (!IsCombatReady || !受教者.IsCombatReady) return;
		if (禁忌 || 受教者.禁忌) return;
		int year = GlData.当前年;
		// 受教者每年只能受教一次；指导者每次成功指导都有「教学相长」收益（由当年尚未受教的后辈数量自然限制）。
		if (受教者._lastGuidedYear == year) return;
		受教者._lastGuidedYear = year;

		int realmDiff = Mathf.Max((int)境界 - (int)受教者.境界, 1);
		// 境界差每多 1 重：受教者系数 +0.5，指导者系数 ×0.7（差 1 重时为 1.0，之后递减）。
		double learnerFactor = 1.0 + 0.5 * (realmDiff - 1);
		double guideFactor = Mathf.Pow(0.7, realmDiff - 1);
		double learnerCult = SafeGain((受教者.修为上限 * 0.03 + 受教者.资质 * 1.0) * learnerFactor);
		double guideCult = SafeGain((修为上限 * 0.005 + 资质 * 0.25) * guideFactor);

		var contact = (GlobalPosition + 受教者.GlobalPosition) * 0.5f;
		VisualFx.Friendly(contact, BodyColor, true);
		PlayGlowPulse();
		受教者.PlayGlowPulse();

		// 受教者先受益（修为/生命），再给指导者少量「教学相长」修为回报（不增长生命与资质）。
		if (受教者.IsCombatReady) {
			受教者.应用属性(设定.属性名.修为, learnerCult);
			// 受教者的额外生命恢复同样随境界差变化（差 1 重为 2%，此后随受教系数递增）。
			if (受教者.IsCombatReady) RestoreLife(受教者, 0.02 * learnerFactor);
		}
		if (IsCombatReady) {
			应用属性(设定.属性名.修为, guideCult);
		}
	}

	public void 出生() {
		if (_born) return;
		_born = true;
		GlData.RegisterBall(this);
		AddToGroup("武者");
		PlayGlowPulse();
		VisualFx.Spawn(GlobalPosition, BodyColor);
	}

	public override void _PhysicsProcess(double delta) {
		float dt = (float)delta;
		UpdateTipStack(_tipsUp, false, dt);
		UpdateTipStack(_tipsDown, true, dt);
		if (_tipsUp.Count == 0 && _tipsDown.Count == 0) {
			SetPhysicsProcess(false);
		}
	}

	private void UpdateTipStack(List<TipEntry> tips, bool loss, float dt) {
		for (int i = tips.Count - 1; i >= 0; i--) {
			TipEntry entry = tips[i];
			if (entry.AnimTime < TipCountTime) {
				entry.AnimTime += dt;
				float t = Mathf.Clamp(entry.AnimTime / TipCountTime, 0f, 1f);
				float eased = 1f - (1f - t) * (1f - t);
				entry.DisplayValue = entry.AnimFrom + (entry.TargetValue - entry.AnimFrom) * eased;
				if (t >= 1f) {
					entry.DisplayValue = entry.TargetValue;
				}
				UpdateTipText(entry);
			} else if (!entry.Fading) {
				entry.HoldRemaining -= dt;
				if (entry.HoldRemaining <= 0f) {
					entry.Fading = true;
					entry.FadeRemaining = TipFadeTime;
				}
			}
			if (entry.Fading) {
				entry.FadeRemaining -= dt;
				float alpha = Mathf.Clamp(entry.FadeRemaining / TipFadeTime, 0f, 1f);
				entry.Label.Modulate = new Color(1f, 1f, 1f, alpha);
				if (entry.FadeRemaining <= 0f) {
					tips.RemoveAt(i);
					RelayoutTips(loss);
					ReleaseTip(entry);
					continue;
				}
			}
			if (!Mathf.IsEqualApprox(entry.CurrentY, entry.TargetY)) {
				entry.CurrentY = Mathf.MoveToward(entry.CurrentY, entry.TargetY, TipPushSpeed * dt);
				entry.Label.Position = GetTipPosition(entry);
			}
		}
	}

	private void ClearPendingTips() {
		for (int i = 0; i < _tipsUp.Count; i++) {
			ReleaseTip(_tipsUp[i]);
		}
		for (int i = 0; i < _tipsDown.Count; i++) {
			ReleaseTip(_tipsDown[i]);
		}
		_tipsUp.Clear();
		_tipsDown.Clear();
	}

	public void 过月() {
		if (禁忌) return;
		修为 += 资质;
	}

	public void 过年() {
		if (禁忌) return;
		年龄 += 1;
	}

	private void 发动攻击(Ball 敌人) {
		if (!IsCombatReady || 敌人 is null || !GodotObject.IsInstanceValid(敌人) || !敌人.IsCombatReady) return;
		int realm = (int)境界;
		int enemyRealm = (int)敌人.境界;
		var 攻击力 = Mathf.CeilToInt(15 * (realm * 1.25 + 1.0) * 攻击);
		var enemyRealmFactor = Mathf.Max(enemyRealm, 1);
		var 收获 = Mathf.Min(Mathf.Min(
				Mathf.Snapped(敌人.修为上限 * 0.05 * Mathf.Max(1.0 - realm * 0.05, 0.05) * (1.0 + 资质 / (1.0 + realm * 0.1)), 0.1),
				攻击力 * (1.0 + 资质 + realm * 0.1)),
			敌人.修为上限 * (1.0 + realm * 0.1) * (敌人.资质 / enemyRealmFactor));
		if (!double.IsFinite(收获)) 收获 = 0.0;
		敌人.应用属性(设定.属性名.生命, -攻击力);
		应用属性(设定.属性名.修为, 收获);
		if (!敌人.IsCombatReady || 敌人.生命 > 0) return;

		// 先结算击杀奖励/资质与击杀数，再宣告死亡，避免死亡后仍对被击杀者读取状态。
		int kills = 击杀数 + 1;
		var x = 敌人.修为上限 * 0.1;
		int enemyRealmForReward = enemyRealm;
		double enemyAptitude = 敌人.资质;
		double enemyLifeCap = 敌人.生命上限;
		bool enemyWasTaboo = 敌人.禁忌;
		double aptitudeGain;
		if (敌人.禁忌) {
			// 灭杀禁忌球：按固定比例拆取遗泽，不再沿用武圣境界倍率（原本 1.5×资质会被禁地累计值放大到极端夸张）。
			// 长局中仍可出现较大数值，但仅来自确定性成长，不添加随机暴击或爆发概率。
			x += enemyAptitude * 0.05;
			aptitudeGain = Mathf.Max(enemyAptitude * 0.2, 0.1);
		} else if (realm <= enemyRealmForReward) {
			x += 敌人.累计修为 * 0.05;
			x += GD.RandRange(敌人.修为 * 0.7, 敌人.修为);
			x *= 1 + (enemyRealmForReward - realm) * 0.1;
			aptitudeGain = Mathf.Max(enemyAptitude * 0.75 * (1.0 + enemyRealmForReward * 0.1), 0.1);
		} else {
			int diff = realm - enemyRealmForReward;
			x += 敌人.累计修为 * 0.05 / (diff + 1);
			x += (1.0 / diff) * GD.RandRange(敌人.修为 * 0.5, 敌人.修为 * 0.8);
			aptitudeGain = Mathf.Max(enemyAptitude * 0.5 / (diff + 1), 0.1);
		}
		if (!double.IsFinite(x)) x = 0.0;
		if (!double.IsFinite(aptitudeGain)) aptitudeGain = 0.1;
		敌人.死(this);
		击杀数 = kills;
		if (!IsCombatReady) return;
		应用属性(设定.属性名.资质, Mathf.Snapped(aptitudeGain, 0.1));
		应用属性(设定.属性名.攻击, 0.1);
		if (enemyWasTaboo && !禁忌) {
			// 灭杀禁忌的奖励：自身修为上限减少 5%，上限更低意味着突破门槛更低、更易突破（向上取整，至少 1，保底保留 1 点上限）。
			int capLoss = Mathf.CeilToInt(修为上限 * 0.05f);
			capLoss = Mathf.Clamp(capLoss, 0, Mathf.Max(修为上限 - 1, 0));
			if (capLoss > 0) 应用属性(设定.属性名.修为上限, -capLoss);
		}
		if (!禁忌) {
			应用属性(设定.属性名.修为, Mathf.Snapped(x, 0.1));
		} else {
			// 禁忌之球杀敌回复生命（确定性回报）；溢出仅以半数转化为生命上限，避免越杀越厚。
			int lifeGain = Mathf.CeilToInt(enemyLifeCap * 0.08 + enemyRealmForReward * 3.0);
			if (lifeGain > 0) {
				int missingLife = Mathf.Max(生命上限 - 生命, 0);
				int healed = Mathf.Min(lifeGain, missingLife);
				if (healed > 0) 应用属性(设定.属性名.生命, healed);
				int overflow = lifeGain - healed;
				int capGain = overflow / 2;
				if (capGain > 0) {
					应用属性(设定.属性名.生命上限, capGain);
					应用属性(设定.属性名.生命, capGain);
				}
			}
		}
	}

	private void 死(Ball 敌人) {
		if (敌人 is null || 敌人 == this || 已死) return;
		死($"被 [color={敌人.ColorHtml}][font_size=21]{敌人.名字}【{敌人.RealmName}】[/font_size][/color]杀死了", DeathFxStyle.Combat, 敌人.BodyColor, 敌人);
	}

	public void 死(string 死因 = "", DeathFxStyle style = DeathFxStyle.Normal, Color? accent = null, Node2D killer = null) {
		if (已死) return;
		已死 = true;
		AnnouncementRegistry.MarkDead(GetInstanceId(), Generation, GlobalPosition);
		RemoveFromGroup("武者");
		RemoveFromGroup(身份);
		GlData.UnregisterBall(this);
		ClearPendingTips();
		SetPhysicsProcess(false);
		Body.Visible = false;
		_badge?.Hide();
		OnDeath(死因, style, accent ?? BodyColor, killer);
		EmitSignal(SignalName.死亡事件, 死因);
		SetDeferred(SleepingProp, true);
		SetDeferred(FreezeProp, true);
		_collisionShape ??= GetNode<CollisionShape2D>("CollisionShape2D");
		_collisionShape.SetDeferred(DisabledProp, true);
		FreeAfterDelay();
	}

	private void OnDeath(string 死因, DeathFxStyle style, Color accent, Node2D killer) {
		if (IsInsideTree()) {
			VisualFx.Death(GlobalPosition, BodyColor, style, accent, killer);
		}
		Color particleColor = style switch {
			DeathFxStyle.OldAge => BodyColor.Lerp(new Color(1.0f, 0.88f, 0.55f), 0.70f).Lightened(0.25f),
			DeathFxStyle.Combat => accent.Lerp(BodyColor, 0.30f).Lightened(0.32f),
			DeathFxStyle.Ruin => accent.Lerp(BodyColor, 0.35f).Lightened(0.18f),
			_ => BodyColor.Lightened(0.25f)
		};
		int particleAmount;
		float particleLifetime, velocityMin, velocityMax, dampingMin, dampingMax, scaleMin, scaleMax;
		float radialMin = 0f, radialMax = 0f, tangentialMin = 0f, tangentialMax = 0f;
		Vector3 gravity;
		switch (style) {
			case DeathFxStyle.OldAge:
				// 俯视平面：光尘缓慢向外漂散并减速停住，轻微切向漂移，无纵向运动。
				particleAmount = 56; particleLifetime = 1.90f;
				velocityMin = 14f; velocityMax = 42f; gravity = Vector3.Zero;
				dampingMin = 12f; dampingMax = 30f; scaleMin = 0.055f; scaleMax = 0.15f;
				tangentialMin = 8f; tangentialMax = 24f;
				break;
			case DeathFxStyle.Combat:
				// 俯视平面：少量击碎火花向四周迸散；主体能量由 AbsorbStream 吸向对手。
				particleAmount = 30; particleLifetime = 0.48f;
				velocityMin = 70f; velocityMax = 190f; gravity = Vector3.Zero;
				dampingMin = 40f; dampingMax = 95f; scaleMin = 0.03f; scaleMax = 0.085f;
				break;
			case DeathFxStyle.Ruin:
				// 俯视平面：禁地引力旋涡把余烬向中心卷入（负径向加速度 + 切向旋转）。
				particleAmount = 90; particleLifetime = 1.50f;
				velocityMin = 60f; velocityMax = 140f; gravity = Vector3.Zero;
				dampingMin = 2f; dampingMax = 8f; scaleMin = 0.07f; scaleMax = 0.17f;
				radialMin = -300f; radialMax = -140f;
				tangentialMin = 180f; tangentialMax = 340f;
				break;
			default:
				// 普通死亡：平面径向火花爆散后减速消散。
				particleAmount = 60; particleLifetime = 0.85f;
				velocityMin = 65f; velocityMax = 150f; gravity = Vector3.Zero;
				dampingMin = 20f; dampingMax = 55f; scaleMin = 0.05f; scaleMax = 0.12f;
				break;
		}
		var par = GlData.Particles.Instantiate<GpuParticles2D>();
		if (par.ProcessMaterial is ParticleProcessMaterial mat) {
			mat = (ParticleProcessMaterial)mat.Duplicate();
			par.ProcessMaterial = mat;
			mat.Spread = 180f;
			mat.InitialVelocityMin = velocityMin;
			mat.InitialVelocityMax = velocityMax;
			mat.Gravity = gravity;
			mat.DampingMin = dampingMin;
			mat.DampingMax = dampingMax;
			mat.ScaleMin = scaleMin;
			mat.ScaleMax = scaleMax;
			mat.RadialAccelMin = radialMin;
			mat.RadialAccelMax = radialMax;
			mat.TangentialAccelMin = tangentialMin;
			mat.TangentialAccelMax = tangentialMax;
		}
		_particleAddMaterial ??= new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add };
		par.Material = _particleAddMaterial;
		par.Amount = particleAmount;
		par.Lifetime = particleLifetime * Engine.TimeScale;
		par.Explosiveness = 1f;
		par.Randomness = 0.6f;
		par.Modulate = particleColor;
		par.ZIndex = 9;
		// 物理插值开启时，新建节点入树首帧会沿用默认变换在屏幕原点上绘制；一次性死亡粒子关闭插值，
		// 避免发射首帧在 (0,0) 闪现一帧白色粒子光斑。
		par.PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off;
		AddSibling(par);
		par.GlobalPosition = GlobalPosition;
		par.Emitting = true;
		if (禁忌) {
			// 禁忌之球死亡发布专属特殊公告（公告与日志共用同一条，避免重复刷屏），并附带其属性。
			GlData.Announce(
				$"[color={ColorHtml}][font_size=21]【{名字}】[/font_size][/color]·禁忌之球{死因}——禁忌陨落，万色之敌终归尘土！\n[font_size=18]{FormatTabooAttributes()}[/font_size]",
				AnnouncementKind.TabooDeath,
				CreateAnnouncementSubject(AnnouncementRole.Victim));
			// 禁忌陨落：机缘发球区投下一颗彩色百分比机缘球（在 OnDeath 物理回调内，由 GlData/Main 负责延迟入树）。
			// 决斗场中不再发机缘球。
			if (!GlData.DuelActive) {
				GlData.NotifyTabooDied(new GlData.TabooLegacySnapshot {
					Aptitude = 资质,
					Attack = 攻击,
					LifeCap = 生命上限,
					Life = 生命,
					Realm = (int)境界,
					Color = BodyColor
				});
			}
		} else {
			GlData.MainLog($"[color={ColorHtml}][font_size=21]{名字}【{RealmName}】[/font_size][/color]{死因}：享年{年龄}岁");
		}
		AnnounceFounderDeath(死因);
	}

	/// <summary>
	/// 开道者陨落公告：同一武者可能先后成为多个境界的首位突破者。
	/// 单境界沿用原格式；多境界时合并为一条公告，避免同一死因重复多次。
	/// </summary>
	private void AnnounceFounderDeath(string 死因) {
		int count = _founderRealms.Count;
		if (count == 0) return;
		var realms = new List<string>(count);
		for (int i = 0; i < count; i++) {
			string realm = _founderRealms[i];
			if (string.IsNullOrEmpty(realm)) continue;
			if (!realms.Contains(realm)) realms.Add(realm);
		}
		if (realms.Count == 0) return;
		string death = string.IsNullOrEmpty(死因) ? "陨落了" : 死因;
		if (realms.Count == 1) {
			string line = $"[color={ColorHtml}][font_size=21]【{realms[0]}】[/font_size][/color]开道者[color={ColorHtml}][font_size=21]【{名字}】[/font_size][/color]{death}";
			// Announce 本身会同时写入江湖纪事日志，不再额外 MainLog，避免同一陨落事件重复两条。
			GlData.Announce($"开道者陨落——{line}", AnnouncementKind.FounderDeath, CreateAnnouncementSubject(AnnouncementRole.Victim));
			return;
		}
		string realmText = string.Join("·", realms);
		string merged = $"[color={ColorHtml}][font_size=21]【{名字}】[/font_size][/color]身兼[color={ColorHtml}][font_size=21]【{realmText}】[/font_size][/color]开道者，{death}";
		GlData.Announce($"开道者陨落——{merged}", AnnouncementKind.FounderDeath, CreateAnnouncementSubject(AnnouncementRole.Victim));
	}

	private async void FreeAfterDelay() {
		await ToSignal(GetTree().CreateTimer(2, processAlways: false), Timer.SignalName.Timeout);
		if (GodotObject.IsInstanceValid(this) && !IsQueuedForDeletion()) {
			Visible = false;
			QueueFree();
		}
	}

	private void CreateInheritance(bool multiplyAttack) {
		if (禁忌 || GlData.DuelActive) return;
		var parent = GetParent();
		if (parent is null) return;
		Vector2 pos = GlobalPosition;
		var cc = GlData.Inherited.Instantiate<传承>();
		cc.名字 = 名字;
		cc.身份 = 设定.阵营.ContainsKey(身份) ? 身份 : 设定.禁忌阵营;
		int realm = (int)境界;
		double factor = 1.0 + realm * 0.1;
		cc.属性 = new() {
			资质 = 资质 * factor,
			修为 = 总修为 * 0.25 * factor,
			生命 = (生命 * 0.5 + 生命上限 * 0.1) * factor,
			攻击 = multiplyAttack ? 攻击 * factor : 攻击
		};
		// 寿命越短（或寿命为负）时至少保留一个很短的倒计时，避免 Tween 时长为负/零导致状态错乱。
		cc.Duration = Mathf.Max(寿命 * (1.0 + realm * 0.2) * 0.5, 0.5);
		Callable.From(() => {
			if (!GodotObject.IsInstanceValid(cc)) return;
			if (!GodotObject.IsInstanceValid(parent) || !parent.IsInsideTree()) {
				cc.Free();
				return;
			}
			if (cc.GetParent() is not null) return;
			// 入树前先写入目标位置，避免场景默认 position 被物理插值成首帧闪影。
			if (parent is Node2D parent2D) cc.Position = parent2D.ToLocal(pos);
			parent.AddChild(cc);
			cc.GlobalPosition = pos;
			cc.ResetPhysicsInterpolation();
		}).CallDeferred();
	}

	private void 突破() {
		if (_breakingThrough || 禁忌 || 已死 || 境界 == 设定.境界.武圣) return;
		_breakingThrough = true;
		try {
			var reached = new List<string>(4);
			var founderRealms = new List<string>(4);
			int totalAge = 0;
			double totalApt = 0.0;
			int totalLife = 0;
			double totalAtk = 0.0;
			for (int guard = 0; guard < 16; guard++) {
				if (禁忌 || 已死 || 境界 == 设定.境界.武圣 || 修为 <= 修为上限) break;
				if (IsInsideTree()) {
					VisualFx.Breakthrough(GlobalPosition, BodyColor);
					PlayGlowPulse();
				}
				累计修为 += 修为上限;
				var old修为上限 = 修为上限;
				RemoveFromGroup(RealmName);
				境界++;
				AddToGroup(RealmName);
				Mul(this, 设定.属性[境界]);
				应用属性(设定.属性名.生命, (int)(生命上限 * 0.1));
				应用属性(设定.属性名.资质, (int)境界 * 0.05);
				修为 -= old修为上限;
				reached.Add(RealmName);
				if (!GlData.境界组.TryAdd(境界, true)) continue;
				开道者 = true;
				UpdateBadge();
				var 属性 = new 设定.属性值 {
					寿命 = (int)(寿命 * 0.2),
					生命 = (int)(生命上限 * 0.1),
					资质 = 0.3 * (1.0 + (int)境界 * 0.1) + (int)境界 * 0.1,
					攻击 = 0.1 + (int)境界 * 0.02
				};
				if (属性.寿命.HasValue) totalAge += (int)属性.寿命.Value;
				if (属性.生命.HasValue) totalLife += (int)属性.生命.Value;
				if (属性.资质.HasValue) totalApt += 属性.资质.Value;
				if (属性.攻击.HasValue) totalAtk += 属性.攻击.Value;
				founderRealms.Add(RealmName);
				应用属性(设定.属性名.寿命, 属性.寿命.Value);
				应用属性(设定.属性名.生命, 属性.生命.Value);
				应用属性(设定.属性名.资质, 属性.资质.Value);
				应用属性(设定.属性名.攻击, 属性.攻击.Value);
				_founderRealms.Add(RealmName);
			}
			if (reached.Count > 0) EmitBreakthroughLog(reached, founderRealms, totalAge, totalLife, totalApt, totalAtk);
		} finally {
			_breakingThrough = false;
		}
	}

	/// <summary>将一次属性变动触发的连续突破合并为一条日志/公告，避免多层突破重复刷屏。</summary>
	private void EmitBreakthroughLog(List<string> reached, List<string> founderRealms, int totalAge, int totalLife, double totalApt, double totalAtk) {
		string realmChain = string.Join("】【", reached);
		if (founderRealms.Count > 0) {
			string founderChain = string.Join("】【", founderRealms);
			string text = $"[color={ColorHtml}][font_size=21]【{名字}】[/font_size][/color]率先突破到[color={ColorHtml}][font_size=21]【{founderChain}】[/font_size][/color]";
			if (founderRealms.Count != reached.Count && reached.Count > 1) text += $"，连破至【{realmChain}】";
			text += $"\n寿命 +{totalAge} 生命 +{totalLife} 资质 +{totalApt:F1} 攻击 +{totalAtk:F1}\n[font_size=18]{FormatAttributes()}[/font_size]";
			GlData.Announce(text, AnnouncementKind.Breakthrough, CreateAnnouncementSubject(AnnouncementRole.Subject));
			return;
		}
		GlData.MainLog(
			$"[color={ColorHtml}][font_size=21]{名字} 突破了【{realmChain}】[/font_size][/color]：[font_size=18]{FormatAttributes()}[/font_size]",
			false);
	}

	private void AddTip(设定.属性名 attribute, double num) {
		if (已死 || num == 0) return;
		TipEntry existing = FindActiveTip(attribute);
		if (existing is not null) {
			existing.TargetValue += num;
			existing.AnimFrom = existing.DisplayValue;
			existing.AnimTime = 0f;
			existing.HoldRemaining = TipHoldTime;
			if (existing.Fading) {
				existing.Fading = false;
				existing.FadeRemaining = TipFadeTime;
				existing.Label.Modulate = Colors.White;
			}
			SetPhysicsProcess(true);
			return;
		}

		bool loss = num < 0;
		List<TipEntry> tips = loss ? _tipsDown : _tipsUp;
		TipEntry entry = AcquireTip(loss);
		entry.Label.MoveToFront();
		entry.Attribute = attribute;
		entry.Loss = loss;
		entry.TargetValue = num;
		entry.DisplayValue = num;
		entry.AnimFrom = num;
		entry.AnimTime = TipCountTime;
		entry.HoldRemaining = TipHoldTime;
		entry.FadeRemaining = TipFadeTime;
		entry.Fading = false;
		entry.LastText = "";
		entry.Label.Visible = true;
		entry.Label.Modulate = Colors.White;
		UpdateTipText(entry, true);
		entry.CurrentY = entry.TargetY = GetTipBaseY(loss);
		entry.Label.Position = GetTipPosition(entry);
		entry.Label.ResetPhysicsInterpolation();
		tips.Insert(0, entry);
		if (tips.Count > MaxTipsPerDirection) {
			TipEntry oldest = tips[^1];
			tips.RemoveAt(tips.Count - 1);
			ReleaseTip(oldest);
		}
		RelayoutTips(loss);
		SetPhysicsProcess(true);
	}

	private TipEntry FindActiveTip(设定.属性名 attribute) {
		for (int i = 0; i < _tipsUp.Count; i++) {
			if (_tipsUp[i].Attribute == attribute) return _tipsUp[i];
		}
		for (int i = 0; i < _tipsDown.Count; i++) {
			if (_tipsDown[i].Attribute == attribute) return _tipsDown[i];
		}
		return null;
	}

	private bool BadgeShowing => _badge is not null && _badge.GetParent() == this && _badge.IsShowing;

	private float GetTipBaseY(bool loss) {
		if (BadgeShowing) {
			if (loss && !_badge.IsAbove) return _badge.PlateBottom + TipBadgeGap;
			if (!loss && _badge.IsAbove) return _badge.PlateTop - TipBadgeGap - TipBoxHeight;
		}
		return loss ? TipLossBaseY : TipGainBaseY;
	}

	private void RelayoutTips(bool loss) {
		List<TipEntry> tips = loss ? _tipsDown : _tipsUp;
		if (tips.Count == 0) return;
		float baseY = GetTipBaseY(loss);
		float direction = loss ? 1f : -1f;
		for (int i = 0; i < tips.Count; i++) {
			tips[i].TargetY = baseY + direction * i * TipStackStep;
		}
	}

	private static string FormatTipValue(double value) {
		if (Math.Abs(value) < 0.05) {
			value = 0.0;
		}
		return value >= 0 ? $"+{value:F1}" : $"{value:F1}";
	}

	private static void UpdateTipText(TipEntry entry, bool force = false) {
		string text = $"{entry.Attribute} {FormatTipValue(entry.DisplayValue)}";
		if (force || text != entry.LastText) {
			entry.LastText = text;
			entry.Label.Text = text;
			entry.Label.Position = GetTipPosition(entry);
		}
	}

	private static Vector2 GetTipPosition(TipEntry entry) {
		float width = Mathf.Max(TipBoxWidth, entry.Label.Size.X);
		return new Vector2(-width * 0.5f, entry.CurrentY);
	}

	/// <summary>推进光晕着色器时钟（主循环每帧调用一次）。</summary>
	public static void TickTips(double delta) {
		_tipClock += (float)delta;
		_glowMaterial?.SetShaderParameter(GlowFxTimeParam, _tipClock);
	}

	private static Theme GetTipTheme(string identity, Color color) {
		if (TipThemes.TryGetValue(identity, out Theme theme)) return theme;
		theme = new Theme();
		theme.SetFont("font", "Label", ThemeDB.FallbackFont);
		theme.SetFontSize("font_size", "Label", TipFontSize);
		theme.SetConstant("outline_size", "Label", TipOutlineSize);
		theme.SetColor("font_outline_color", "Label", Colors.Black);
		theme.SetColor("font_color", "Label", color);
		TipThemes[identity] = theme;
		return theme;
	}

	private TipEntry AcquireTip(bool loss) {
		Queue<TipEntry> pool = loss ? _tipDownPool : _tipUpPool;
		return pool.Count > 0 ? pool.Dequeue() : CreateTipEntry();
	}

	private TipEntry CreateTipEntry() {
		var label = new Label {
			ZIndex = 1,
			Size = new Vector2(TipBoxWidth, TipBoxHeight),
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			MouseFilter = Control.MouseFilterEnum.Ignore,
			Position = new Vector2(TipBoxLeft, 0f),
			Theme = _tipTheme,
			Visible = false
		};
		AddChild(label);
		return new TipEntry { Label = label };
	}

	private void ReleaseTip(TipEntry entry) {
		entry.Label.Visible = false;
		entry.Label.Modulate = Colors.White;
		entry.Fading = false;
		(entry.Loss ? _tipDownPool : _tipUpPool).Enqueue(entry);
	}

	/// <summary>直接应用属性变化（避免经 Godot 信号回环调用自身），同时仍向外部发射属性事件信号。</summary>
	public void 应用属性(设定.属性名 name, double num) {
		if (num != 0) {
			bool tabooIgnored = 禁忌 && (name == 设定.属性名.寿命 || name == 设定.属性名.年龄 || name == 设定.属性名.修为 || name == 设定.属性名.修为上限);
			if (tabooIgnored) {
				EmitSignal(SignalName.属性事件, (int)name, num);
				return;
			}
			AddTip(name, num);
			switch (name) {
				case 设定.属性名.寿命:
					寿命 += (int)num;
					break;
				case 设定.属性名.年龄:
					年龄 += (int)num;
					break;
				case 设定.属性名.生命上限:
					生命上限 += (int)num;
					break;
				case 设定.属性名.生命:
					生命 += (int)num;
					break;
				case 设定.属性名.修为上限:
					修为上限 += (int)num;
					break;
				case 设定.属性名.修为:
					修为 += num;
					break;
				case 设定.属性名.资质:
					资质 += num;
					break;
				case 设定.属性名.攻击:
					攻击 += num;
					break;
				default: throw new ArgumentOutOfRangeException(nameof(name), name, null);
			}
		}

		EmitSignal(SignalName.属性事件, (int)name, num);
	}

	public static void Add(Ball a, 设定.属性值 b) {
		if (b.寿命 != null) a.寿命 += Mathf.CeilToInt((double)b.寿命);
		if (b.年龄 != null) a.年龄 += Mathf.CeilToInt((double)b.年龄);
		if (b.生命上限 != null) a.生命上限 += Mathf.CeilToInt((double)b.生命上限);
		if (b.生命 != null) a.生命 += Mathf.CeilToInt((double)b.生命);
		if (b.修为上限 != null) a.修为上限 += Mathf.CeilToInt((double)b.修为上限);
		if (b.修为 != null) a.修为 += (double)b.修为;
		if (b.资质 != null) a.资质 += (double)b.资质;
		if (b.攻击 != null) a.攻击 += (double)b.攻击;
	}

	private static void Mul(Ball a, 设定.属性值 b) {
		if (b.寿命 != null) a.寿命 = (int)(a.寿命 * b.寿命);
		if (b.年龄 != null) a.年龄 = (int)(a.年龄 * b.年龄);
		if (b.生命上限 != null) a.生命上限 = (int)(a.生命上限 * b.生命上限);
		if (b.生命 != null) a.生命 = (int)(a.生命 * b.生命);
		if (b.修为上限 != null) a.修为上限 = (int)(a.修为上限 * b.修为上限);
		if (b.修为 != null) a.修为 *= (double)b.修为;
		if (b.资质 != null) a.资质 *= (double)b.资质;
		if (b.攻击 != null) a.攻击 = Mathf.Snapped(a.攻击 * (double)b.攻击, 0.1);
	}
}
