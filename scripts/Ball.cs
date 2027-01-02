using System;
using System.Collections.Generic;
using System.ComponentModel;
using Godot;

namespace 球武道.scripts;

/// <summary>小球所处阶段：World=大世界地图中；Showcase=决斗场展示卡片阶段；Duel=决斗场内。</summary>
public enum BallStage { World, Showcase, Duel }

/// <summary>
/// 纯 C# 小球数据对象（不再是 Godot 节点）。
/// 物理由 BallWorld 的 OnePhysics 世界负责，渲染由 BallWorld 通过 RenderingServer 批绘制；
/// 所有属性、战斗、突破、提示、公告逻辑仍保留在类内，由 BallWorld 在物理步后调用。
/// </summary>
public sealed class Ball {
	public event Action<string>? 死亡事件;
	public event Action<设定.属性名, double>? 属性事件;
	public event Action<Ball, Ball>? 攻击事件;

	private static readonly string[] RealmNames = Enum.GetNames<设定.境界>();
	private static float _tipClock;
	private const float GlowQuadSize = 84f;
	private const int TipFontSize = 16;
	private const int TipOutlineSize = 10;
	private const float TipBoxLeft = -80f;
	private const float TipBoxWidth = 160f;
	internal const float TipBoxHeight = 26f;
	private const float TipHoldTime = 1.5f;
	private const float TipFadeTime = 1.0f;
	private const float TipCountTime = 0.35f;
	private const float TipPushSpeed = 260f;
	private const float TipStackStep = 21f;
	private const float TipGainBaseY = -76f;
	private const float TipLossBaseY = 54f;
	private const float TipBadgeGap = 4f;
	private const int MaxTipsPerDirection = 5;
	/// <summary>禁忌化形时生命算法结果的倍率。</summary>
	private const double TabooDescendLifeScale = 1.5;
	/// <summary>禁忌之球杀敌恢复生命算法结果的倍率。</summary>
	private const double TabooKillHealScale = 1.5;

	private static int _nextTipDrawOrder;
	private readonly Queue<TipEntry> _tipUpPool = new(8);
	private readonly Queue<TipEntry> _tipDownPool = new(8);
	private readonly List<TipEntry> _tipsUp = new(4);
	private readonly List<TipEntry> _tipsDown = new(4);

	public sealed class TipEntry {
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
		/// <summary>提示条文本 RID（由 BallWorld 缓存；仅文本变化时重画）。</summary>
		public Rid TextRid;
		public Rid ParentRid;
		/// <summary>提示条在 TipRid 层内的固定绘制序号（新提示取更大值置顶，复刻旧版 MoveToFront）。</summary>
		public int DrawOrder;
		public string CachedText = "";
		public Color CachedModulate = new(-1f, -1f, -1f, -1f);
	}

	// 一名武者可能先后成为多个境界的首位突破者（开道者）；死亡公告中按境界顺序合并展示。
	private readonly List<string> _founderRealms = [with(capacity: 4)];
	private string _ageText = "";
	private string _colorHtml = "";
	private bool _inheritedCreated;
	private bool _born;
	private bool _removed;
	private int _lastSparYear = -1;
	private int _lastGuidedYear = -1;
	private 设定.属性值 _tabooInherit;
	private bool _hasTabooInherit;
	private bool _breakingThrough;
	private int _realmStyle = -1;
	private float _cultivationFill = -1f;
	private float _glowHitStart = -100f;
	private bool _badgeSuppressed;

	public ulong Id;
	public BallStage Stage = BallStage.World;
	public Vector2 Position;
	public Vector2 Velocity;
	/// <summary>上一物理步的碰撞前速度（复现原 Godot 按 body 逐个同步时先回调者看到的对方旧速度）。</summary>
	public Vector2 PreStepVelocity;
	public Color Modulate = Colors.White;
	public bool Visible = true;
	public bool Freeze;
	public bool Sleeping;
	public float Mass = 1f;

	public int 累计修为;
	public string 名字 = "";
	public string 身份 = "";
	public int 修为上限 = 120;
	public bool 已死;
	public int Generation { get; private set; } = 1;
	/// <summary>禁地圆满化形出的灰色禁忌之球：无寿命、无修为、境界显示「禁忌」、与所有阵营（包括其他无）为敌。</summary>
	public bool 禁忌 { get; private set; }
	public double 资质 = 0.1;
	public double 攻击 = 1.0;

	public Vector2 GlobalPosition { get => Position; set => Position = value; }
	public Vector2 LinearVelocity { get => Velocity; set => Velocity = value; }
	public bool IsAlive => !已死 && !_removed && _born;

	/// <summary>释放该球全部属性提示条占用的文本 RID（由宿主在销毁/重置时调用）。</summary>
	internal void ReleaseAllTipRids() {
		ClearPendingTips();
	}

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

	public Color BodyColor { get; private set; } = Colors.White;
	public string RealmName { get; private set; } = "武徒";
	public bool 开道者 { get; private set; }
	private int _leaderMask;
	public int LeaderMask => _leaderMask;
	public bool BadgeVisible { get; private set; }
	public bool AnnouncementDimmed { get; private set; }
	private static readonly Color AnnouncementDimColor = new(0.62f, 0.64f, 0.70f, 0.82f);

	// ---- 供 BallWorld 渲染读取的数据 ----
	public float GlowHitStart => _glowHitStart;
	public float GlowScale => 禁忌 ? 1.25f : 1.0f + (int)境界 * 0.03f;
	public Color GlowModulate => 禁忌 ? new Color(0.78f, 0.82f, 0.92f, 1f) : Colors.White;
	public float CultivationFill => _cultivationFill;
	public string AgeText => _ageText;
	public Color TipColor => BodyColor;
	public bool HasTips => _tipsUp.Count > 0 || _tipsDown.Count > 0;
	internal List<TipEntry> TipsUp => _tipsUp;
	internal List<TipEntry> TipsDown => _tipsDown;
	public float TipAlpha(TipEntry entry) => entry.Fading ? Mathf.Clamp(entry.FadeRemaining / TipFadeTime, 0f, 1f) : 1f;

	public ulong GetInstanceId() => Id;
	public bool IsInsideTree() => IsAlive;
	public bool IsQueuedForDeletion() => !IsAlive;
	public void ResetPhysicsInterpolation() { }
	public void SetPhysicsProcess(bool enabled) { }
	public void MarkRemoved() { _removed = true; }

	/// <summary>公告高亮期间压低非目标球的视觉权重，不改动阵营色本身。</summary>
	public void SetAnnouncementDim(bool dim) {
		if (AnnouncementDimmed == dim) return;
		AnnouncementDimmed = dim;
		Modulate = dim ? AnnouncementDimColor : Colors.White;
	}

	public AnnouncementSubjectSnapshot CreateAnnouncementSubject(AnnouncementRole role = AnnouncementRole.Subject) {
		return new AnnouncementSubjectSnapshot {
			InstanceId = Id,
			Generation = Generation,
			Name = 名字 ?? "",
			RealmName = RealmName,
			FactionColor = BodyColor,
			Role = role,
			SnapshotPosition = Position,
			IsBuilding = false
		};
	}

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
			OnBadgeLayoutChanged();
		}
	}

	public double 修为 {
		get => field;
		set {
			if (禁忌) {
				field = 0.0;
				return;
			}
			field = Mathf.Snapped(value, 0.1);
			float fill = 修为上限 > 0 ? (float)(field / 修为上限) : 0f;
			if (Math.Abs(fill - _cultivationFill) >= 0.002f) {
				_cultivationFill = fill;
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
		set => field = value;
	} = 100;

	public int 生命 {
		get => field;
		set {
			field = Mathf.Max(0, Mathf.Min(value, 生命上限));
			UpdateAgeLabel();
		}
	} = 100;

	/// <summary>创建球后调用（替代原 _Ready 中的数据初始化部分）。</summary>
	public void InitVisual() {
		BodyColor = 设定.阵营.TryGetValue(身份 ?? "", out var bodyColor) ? bodyColor : 设定.阵营[设定.禁忌阵营];
		_colorHtml = BodyColor.ToHtml();
		UpdateAgeLabel();
		if (禁忌) ApplyTabooVisuals();
	}

	private void UpdateAgeLabel() {
		string text = 禁忌 ? $"生命 {生命}" : $"{GlData.GetAgeGroup(年龄, 寿命)}·{生命}";
		if (text == _ageText) return;
		_ageText = text;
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

	public void PlayGlowPulse() {
		_glowHitStart = _tipClock;
	}

	/// <summary>
	/// 标记为禁忌之球（可在加入世界前安全调用）：归入「无」阵营，禁用修为。外观与继承属性在 ApplyTabooAfterReady 中完成。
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
		RefreshBadge();
	}

	private void ApplyTabooVisuals() {
		_ageText = $"生命 {生命}";
	}

	public void ApplyTabooAfterReady() {
		if (!禁忌) return;
		BodyColor = 设定.阵营[设定.禁忌阵营];
		_colorHtml = BodyColor.ToHtml();
		if (_hasTabooInherit) {
			var inherit = _tabooInherit;
			double apt = inherit.资质 is double a && double.IsFinite(a) ? a : 0.1;
			double dmg = inherit.攻击 is double d && double.IsFinite(d) ? d : 1.0;
			double life = inherit.生命 is double l && double.IsFinite(l) ? l : 0.0;
			境界 = 设定.境界.武圣;
			RealmName = 设定.禁忌境界名;
			资质 = Mathf.Max(apt * 1.2, 0.1);
			攻击 = Mathf.Max(dmg * 1.2, 1.0);
			// 化形生命在当前算法结果（下限 100）基础上再乘以 TabooDescendLifeScale。
			int hp = Mathf.CeilToInt(Mathf.Max(100, Mathf.CeilToInt(life * 1.2 + 80.0)) * TabooDescendLifeScale);
			生命上限 = hp;
			生命 = hp;
		}
		UpdateAgeLabel();
		ApplyTabooVisuals();
	}

	private void RefreshBadge() {
		bool show = !_badgeSuppressed && (开道者 || _leaderMask != 0);
		if (BadgeVisible == show) return;
		BadgeVisible = show;
		OnBadgeLayoutChanged();
	}

	/// <summary>决斗场展示/入场期间暂时隐藏榜首身份牌，避免经典卡片/展示布局被遮挡。</summary>
	public void HideLeaderBadges() {
		_badgeSuppressed = true;
		RefreshBadge();
	}

	/// <summary>展示结束后恢复身份牌显示（由 Main 榜单刷新逻辑重新写入）。</summary>
	public void RestoreLeaderBadgesAfterShowcase() {
		_badgeSuppressed = false;
		RefreshBadge();
	}

	/// <summary>由 Main 在榜单刷新后设置榜首标识位（1=境界，2=杀戮，4=资质）。禁忌之球不参与榜单与身份牌。</summary>
	public void SetLeaderBadges(int mask) {
		if (禁忌) mask = 0;
		if (_leaderMask == mask) return;
		_leaderMask = mask;
		RefreshBadge();
	}

	/// <summary>境界标签相对球心的顶部坐标，供下方/上方身份牌定位。</summary>
	public float GetRealmLabelTopLocal() => BallBadge.RealmLabelTop;

	/// <summary>身份牌显示、隐藏或上下翻面时重排属性提示，避免遮挡。</summary>
	public void OnBadgeLayoutChanged() {
		if (_tipsUp.Count == 0 && _tipsDown.Count == 0) return;
		RelayoutTips(false);
		RelayoutTips(true);
	}

	private void HitFeedback(Ball 敌人) {
		var contact = (Position + 敌人.Position) * 0.5f;
		var color = BodyColor.Lerp(敌人.BodyColor, 0.5f).Lightened(0.2f);
		VisualFx.Hit(contact, color);
		PlayGlowPulse();
		敌人.PlayGlowPulse();
	}

	private bool IsCombatReady => !已死 && IsAlive;

	/// <summary>
	/// 由 BallWorld 在 OnePhysics 碰撞事件同步阶段调用（替代原 Godot BodyEntered）。
	/// useEnemyPreStepVelocity：原 Godot 按体逐个同步状态并发 BodyEntered，先收到回调的一方（自身速度已更新）看到对方的仍是碰撞前速度；
	/// 这会让先回调方常因敌方速度偏大而不攻击，从而复现有概率双方都不攻击/仅后回调方秒杀对方的现象。
	/// </summary>
	public void OnBallEntered(Ball 敌人, bool useEnemyPreStepVelocity = false) {
		if (!IsCombatReady || 敌人 is null || !敌人.IsCombatReady) return;
		if (身份 == 敌人.身份 && 身份 != 设定.禁忌阵营) {
			if (!GlData.DuelActive) FriendlyEncounter(敌人);
			return;
		}
		var 速度 = LinearVelocity.Length() * (1.0 + Mass * 0.2);
		Vector2 enemyVelocity = useEnemyPreStepVelocity ? 敌人.PreStepVelocity : 敌人.LinearVelocity;
		var 敌速 = enemyVelocity.Length() * (1.0 + 敌人.Mass * 0.2);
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

	private void TrySpar(Ball 敌人) {
		if (!IsCombatReady || !敌人.IsCombatReady) return;
		if (禁忌 || 敌人.禁忌) return;
		int year = GlData.当前年;
		if (_lastSparYear == year || 敌人._lastSparYear == year) return;
		_lastSparYear = year;
		敌人._lastSparYear = year;

		double selfCult = SparCultivationGain();
		double otherCult = 敌人.SparCultivationGain();

		var contact = (Position + 敌人.Position) * 0.5f;
		VisualFx.Friendly(contact, BodyColor, false);
		PlayGlowPulse();
		敌人.PlayGlowPulse();

		应用属性(设定.属性名.修为, selfCult);
		if (IsCombatReady) 敌人.应用属性(设定.属性名.修为, otherCult);
	}

	private void TryCoach(Ball 受教者) {
		if (!IsCombatReady || !受教者.IsCombatReady) return;
		if (禁忌 || 受教者.禁忌) return;
		int year = GlData.当前年;
		if (受教者._lastGuidedYear == year) return;
		受教者._lastGuidedYear = year;

		int realmDiff = Mathf.Max((int)境界 - (int)受教者.境界, 1);
		double learnerFactor = 1.0 + 0.5 * (realmDiff - 1);
		double guideFactor = Mathf.Pow(0.7, realmDiff - 1);
		double learnerCult = SafeGain((受教者.修为上限 * 0.03 + 受教者.资质 * 1.0) * learnerFactor);
		double guideCult = SafeGain((修为上限 * 0.005 + 资质 * 0.25) * guideFactor);

		var contact = (Position + 受教者.Position) * 0.5f;
		VisualFx.Friendly(contact, BodyColor, true);
		PlayGlowPulse();
		受教者.PlayGlowPulse();

		if (受教者.IsCombatReady) {
			受教者.应用属性(设定.属性名.修为, learnerCult);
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
		BallWorld.MarkActive(this);
		PlayGlowPulse();
		VisualFx.Spawn(Position, BodyColor);
	}

	/// <summary>提示动画推进（由 BallWorld 每个物理步调用，替代原 _PhysicsProcess）。</summary>
	public void UpdateTips(float dt) {
		UpdateTipStack(_tipsUp, false, dt);
		UpdateTipStack(_tipsDown, true, dt);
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
				if (entry.FadeRemaining <= 0f) {
					tips.RemoveAt(i);
					RelayoutTips(loss);
					ReleaseTip(entry);
					continue;
				}
			}
			if (!Mathf.IsEqualApprox(entry.CurrentY, entry.TargetY)) {
				entry.CurrentY = Mathf.MoveToward(entry.CurrentY, entry.TargetY, TipPushSpeed * dt);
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
		if (!IsCombatReady || 敌人 is null || !敌人.IsCombatReady) return;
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

		int kills = 击杀数 + 1;
		var x = 敌人.修为上限 * 0.1;
		int enemyRealmForReward = enemyRealm;
		double enemyAptitude = 敌人.资质;
		double enemyLifeCap = 敌人.生命上限;
		bool enemyWasTaboo = 敌人.禁忌;
		double aptitudeGain;
		if (敌人.禁忌) {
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
			int capLoss = Mathf.CeilToInt(修为上限 * 0.05f);
			capLoss = Mathf.Clamp(capLoss, 0, Mathf.Max(修为上限 - 1, 0));
			if (capLoss > 0) 应用属性(设定.属性名.修为上限, -capLoss);
		}
		if (!禁忌) {
			应用属性(设定.属性名.修为, Mathf.Snapped(x, 0.1));
		} else {
			// 杀敌恢复的生命在当前算法结果基础上再乘以 TabooKillHealScale（溢出转化的生命上限仍按半数计算）。
			int baseLifeGain = Mathf.CeilToInt(enemyLifeCap * 0.08 + enemyRealmForReward * 3.0);
			int lifeGain = Mathf.CeilToInt(baseLifeGain * TabooKillHealScale);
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
		死($"被 [color={敌人.ColorHtml}][b]{敌人.名字}【{敌人.RealmName}】[/b][/color]杀死了", DeathFxStyle.Combat, 敌人.BodyColor, 敌人);
	}

	public void 死(string 死因 = "", DeathFxStyle style = DeathFxStyle.Normal, Color? accent = null, Ball killer = null) {
		if (已死) return;
		已死 = true;
		AnnouncementRegistry.MarkDead(Id, Generation, Position);
		GlData.UnregisterBall(this);
		BallWorld.ForgetBall(this);
		ClearPendingTips();
		Visible = false;
		BadgeVisible = false;
		OnDeath(死因, style, accent ?? BodyColor, killer);
		死亡事件?.Invoke(死因);
		BallWorld.NotifyDeath(this);
	}

	private void OnDeath(string 死因, DeathFxStyle style, Color accent, Ball killer) {
		if (IsAlive) {
			VisualFx.Death(Position, BodyColor, style, accent, killer);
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
				particleAmount = 56; particleLifetime = 1.90f;
				velocityMin = 14f; velocityMax = 42f; gravity = Vector3.Zero;
				dampingMin = 12f; dampingMax = 30f; scaleMin = 0.055f; scaleMax = 0.15f;
				tangentialMin = 8f; tangentialMax = 24f;
				break;
			case DeathFxStyle.Combat:
				particleAmount = 30; particleLifetime = 0.48f;
				velocityMin = 70f; velocityMax = 190f; gravity = Vector3.Zero;
				dampingMin = 40f; dampingMax = 95f; scaleMin = 0.03f; scaleMax = 0.085f;
				break;
			case DeathFxStyle.Ruin:
				particleAmount = 90; particleLifetime = 1.50f;
				velocityMin = 60f; velocityMax = 140f; gravity = Vector3.Zero;
				dampingMin = 2f; dampingMax = 8f; scaleMin = 0.07f; scaleMax = 0.17f;
				radialMin = -300f; radialMax = -140f;
				tangentialMin = 180f; tangentialMax = 340f;
				break;
			default:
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
		var main = Main.Instance;
		if (main is not null && GodotObject.IsInstanceValid(main) && main.地图 is { } map && GodotObject.IsInstanceValid(map)) {
			par.Amount = particleAmount;
			par.Lifetime = particleLifetime * Engine.TimeScale;
			par.Explosiveness = 1f;
			par.Randomness = 0.6f;
			par.Modulate = particleColor;
			par.ZIndex = 9;
			par.PhysicsInterpolationMode = Node.PhysicsInterpolationModeEnum.Off;
			map.AddChild(par);
			par.GlobalPosition = Position;
			par.Emitting = true;
		} else {
			par.QueueFree();
		}
		if (禁忌) {
			GlData.Announce(
				$"[color={ColorHtml}][b]【{名字}】[/b][/color]·禁忌之球{死因}——禁忌陨落，万色之敌终归尘土！\n[font_size=18]{FormatTabooAttributes()}[/font_size]",
				AnnouncementKind.TabooDeath,
				CreateAnnouncementSubject(AnnouncementRole.Victim));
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
			GlData.MainLog($"[color={ColorHtml}][b]{名字}【{RealmName}】[/b][/color]{死因}：享年{年龄}岁");
		}
		AnnounceFounderDeath(死因);
	}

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
			string line = $"[color={ColorHtml}][b]【{realms[0]}】[/b][/color]开道者[color={ColorHtml}][b]【{名字}】[/b][/color]{death}";
			GlData.Announce($"开道者陨落——{line}", AnnouncementKind.FounderDeath, CreateAnnouncementSubject(AnnouncementRole.Victim));
			return;
		}
		string realmText = string.Join("·", realms);
		string merged = $"[color={ColorHtml}][b]【{名字}】[/b][/color]身兼[color={ColorHtml}][b]【{realmText}】[/b][/color]开道者，{death}";
		GlData.Announce($"开道者陨落——{merged}", AnnouncementKind.FounderDeath, CreateAnnouncementSubject(AnnouncementRole.Victim));
	}

	private void CreateInheritance(bool multiplyAttack) {
		if (禁忌 || GlData.DuelActive) return;
		var main = Main.Instance;
		if (main is null || !GodotObject.IsInstanceValid(main) || !main.IsInsideTree()) return;
		Vector2 pos = Position;
		string inheritanceIdentity = 设定.阵营.ContainsKey(身份) ? 身份 : 设定.禁忌阵营;
		int realm = (int)境界;
		double factor = 1.0 + realm * 0.1;
		var inheritStats = new 设定.属性值 {
			资质 = 资质 * factor,
			修为 = 总修为 * 0.25 * factor,
			生命 = (生命 * 0.5 + 生命上限 * 0.1) * factor,
			攻击 = multiplyAttack ? 攻击 * factor : 攻击
		};
		double duration = Mathf.Max(寿命 * (1.0 + realm * 0.2) * 0.5, 0.5);
		// 去节点化：由 BallWorld 宿主延迟创建数据对象与渲染层（保持物理回调安全）。
		BallWorld.SpawnInheritance(pos, 名字, inheritanceIdentity, inheritStats, duration);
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
				if (IsAlive) {
					VisualFx.Breakthrough(Position, BodyColor);
					PlayGlowPulse();
				}
				累计修为 += 修为上限;
				var old修为上限 = 修为上限;
				境界++;
				Mul(this, 设定.属性[境界]);
				应用属性(设定.属性名.生命, (int)(生命上限 * 0.1));
				应用属性(设定.属性名.资质, (int)境界 * 0.05);
				修为 -= old修为上限;
				reached.Add(RealmName);
				if (!GlData.境界组.TryAdd(境界, true)) continue;
				开道者 = true;
				RefreshBadge();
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

	private void EmitBreakthroughLog(List<string> reached, List<string> founderRealms, int totalAge, int totalLife, double totalApt, double totalAtk) {
		string realmChain = string.Join("】【", reached);
		if (founderRealms.Count > 0) {
			string founderChain = string.Join("】【", founderRealms);
			string text = $"[color={ColorHtml}][b]【{名字}】[/b][/color]率先突破到[color={ColorHtml}][b]【{founderChain}】[/b][/color]";
			if (founderRealms.Count != reached.Count && reached.Count > 1) text += $"，连破至【{realmChain}】";
			text += $"\n寿命 +{totalAge} 生命 +{totalLife} 资质 +{totalApt:F1} 攻击 +{totalAtk:F1}\n[font_size=18]{FormatAttributes()}[/font_size]";
			GlData.Announce(text, AnnouncementKind.Breakthrough, CreateAnnouncementSubject(AnnouncementRole.Subject));
			return;
		}
		GlData.MainLog(
			$"[color={ColorHtml}][b]{名字} 突破了【{realmChain}】[/b][/color]：[font_size=18]{FormatAttributes()}[/font_size]",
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
			}
			return;
		}

		bool loss = num < 0;
		List<TipEntry> tips = loss ? _tipsDown : _tipsUp;
		TipEntry entry = AcquireTip(loss);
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
		UpdateTipText(entry, true);
		entry.CurrentY = entry.TargetY = GetTipBaseY(loss);
		entry.DrawOrder = ++_nextTipDrawOrder;
		tips.Insert(0, entry);
		if (tips.Count > MaxTipsPerDirection) {
			TipEntry oldest = tips[^1];
			tips.RemoveAt(tips.Count - 1);
			ReleaseTip(oldest);
		}
		RelayoutTips(loss);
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

	private bool BadgeShowing => BadgeVisible;

	private float GetTipBaseY(bool loss) {
		if (BadgeShowing) {
			bool above = BallBadge.IsAbove(Position.Y);
			if (loss && !above) return BallBadge.PlateBottomFor(above) + TipBadgeGap;
			if (!loss && above) return BallBadge.PlateTopFor(above) - TipBadgeGap - TipBoxHeight;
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

	public static string FormatTipValue(double value) {
		if (Math.Abs(value) < 0.05) {
			value = 0.0;
		}
		return value >= 0 ? $"+{value:F1}" : $"{value:F1}";
	}

	private static void UpdateTipText(TipEntry entry, bool force = false) {
		string text = $"{entry.Attribute} {FormatTipValue(entry.DisplayValue)}";
		if (force || text != entry.LastText) {
			entry.LastText = text;
		}
	}

	/// <summary>推进光晕着色器时钟（主循环每帧调用一次）。</summary>
	public static void TickTips(double delta) {
		_tipClock += (float)delta;
		BallWorld.SetFxTime(_tipClock);
	}

	private TipEntry AcquireTip(bool loss) {
		Queue<TipEntry> pool = loss ? _tipDownPool : _tipUpPool;
		return pool.Count > 0 ? pool.Dequeue() : new TipEntry();
	}

	private void ReleaseTip(TipEntry entry) {
		entry.Fading = false;
		if (entry.TextRid.IsValid) {
			RenderingServer.FreeRid(entry.TextRid);
			entry.TextRid = default;
		}
		entry.ParentRid = default;
		entry.CachedText = "";
		entry.CachedModulate = new(-1f, -1f, -1f, -1f);
		(entry.Loss ? _tipDownPool : _tipUpPool).Enqueue(entry);
	}

	/// <summary>由 BallWorld 在文本 RID 上绘制提示条。每条提示使用独立缓存 RID，位置/透明度变化不重画字形。</summary>
	public static void DrawTipList(BallWorldHost host, Rid parentRid, Ball b, List<TipEntry> tips, Vector2 pos, Color bodyColor, Color modulate, int fs,
		TextServer.JustificationFlag jst, TextServer.Direction dir, TextServer.Orientation orient) {
		for (int i = 0; i < tips.Count; i++) {
			TipEntry entry = tips[i];
			float alpha = b.TipAlpha(entry);
			if (alpha <= 0.001f) continue;
			string text = entry.LastText;
			if (string.IsNullOrEmpty(text)) continue;
			float width = Mathf.Max(TipBoxWidth, host.GetStringWidth(text, fs));
			host.DrawTipEntry(entry, parentRid, pos, text, width, alpha, bodyColor, modulate, fs, jst, dir, orient);
		}
	}

	public void 应用属性(设定.属性名 name, double num) {
		if (num != 0) {
			bool tabooIgnored = 禁忌 && (name == 设定.属性名.寿命 || name == 设定.属性名.年龄 || name == 设定.属性名.修为 || name == 设定.属性名.修为上限);
			if (tabooIgnored) {
				属性事件?.Invoke(name, num);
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

		属性事件?.Invoke(name, num);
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
