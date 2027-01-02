using System;
using Godot;

namespace 球武道.scripts;

/// <summary>
/// 禁地（传承倒计时归零后由传承转化而来，或出生即禁地）：
/// 四色武者皆可闯入；异阵营闯入被抽走半数资质/修为、获得半数遗泽攻击并损耗生命；
/// 若闯入但未陨落则禁地覆灭（发出「禁地覆灭」公告并通知机缘发球区投球，携带遗泽快照决定小球初始属性）；
/// 若武者被吸死则禁地吞噬精魄成长（阵营色混入、成长值++、引力与粒子增强），首次血祭宣告「禁地出世」；
/// 成长圆满后化形为灰色禁忌之球降世（「禁忌降世」）。
/// 禁忌之球（「无」）吞噬禁地时直接吸走遗泽增加属性，不触发机缘发球。
/// 去节点化：不再拥有场景节点，由 BallWorldHost 列表管理并经 RenderingServer 直接绘制（含 RS 粒子）。
/// </summary>
public sealed class 禁地 {
	internal const string FillRatioProp = "fill_ratio";
	internal const string MatureParam = "mature";
	internal const string GrowthParam = "growth";
	internal const string WarmTintParam = "warm_tint";
	internal const string ColdTintParam = "cold_tint";
	internal const string GrowthProgressParam = "progress";

	private static readonly Color RuinTint = new(0.80f, 0.84f, 0.92f);
	public static readonly Color RuinAccent = new(0.62f, 0.78f, 1.0f, 0.92f);
	/// <summary>禁地所属的「无」阵营（化形后的禁忌之球同属此阵营，彼此也为敌）。</summary>
	public const string RuinIdentity = 设定.禁忌阵营;
	public const int MaxGrowth = 24;
	/// <summary>禁地吞噬精魄的属性成长倍率：整体小幅上调遗泽积累速度。</summary>
	private const double GrowthGainScale = 1.25;
	/// <summary>单个刻度点亮后的常驻高亮衰减速度（每秒衰减量）。</summary>
	private const float GrowthFlashDecay = 1.15f;

	public ulong Id;
	public Vector2 Position;
	public 设定.属性值 属性;
	public string 名字;
	/// <summary>禁地始终属于独立阵营「禁地/无」。</summary>
	public string 身份 = RuinIdentity;

	internal FieldVisual Visual;
	internal bool Removed;

	/// <summary>禁地吞噬陨落武者成长后的阶段（0=尚未出世）。</summary>
	public int 成长阶段 => _growth;

	private int _计时;
	private float _growthFlashPulse;
	private float _growthFlashTime = 99f;
	private bool _depleting;
	private bool _announcementDimmed;
	private int _growth;
	private Color _baseModulate = RuinTint;
	private Color _factionModulate = RuinAccent;
	/// <summary>白色方块（MeshInstance2D）的 alpha：首次成长后降为 0.5。</summary>
	internal float SquareAlpha = 0.5f;
	/// <summary>原 GPUParticles2D 状态：首次成长（_growth==1）后开始发射，此后每次成长 +2 粒（上限 37）。</summary>
	internal bool ParticlesEmitting;
	internal int ParticlesAmount = 5;
	/// <summary>原 Area2D 点引力强度；由 BallWorld.ApplyRuinGravity 每物理步按旧 Godot 公式（含 Ball.GravityScale）施加到球。</summary>
	internal float Gravity = 0f;

	internal int 计时 => _计时;
	internal bool Depleting => _depleting;
	internal bool AnnouncementDimmed => _announcementDimmed;
	internal int Growth => _growth;
	internal float GrowthFlashPulse => _growthFlashPulse;
	internal float GrowthFlashTime => _growthFlashTime;
	internal Color BaseModulate => _baseModulate;
	internal Color FactionModulate => _factionModulate;
	internal float GrowthProgress => Mathf.Clamp(_growth / (float)MaxGrowth, 0f, 1f);
	internal Color RingModulate => new(RuinAccent.R, RuinAccent.G, RuinAccent.B, 0.82f);

	/// <summary>初始化（对应原 _Ready）。由宿主在创建时调用。</summary>
	internal void Init() {
		身份 = RuinIdentity;
		_factionModulate = RuinAccent;
		_baseModulate = RuinTint;
		_计时 = 0;
		_growth = 0;
		SquareAlpha = 1f;
		ParticlesEmitting = false;
		ParticlesAmount = 5;
		Gravity = 0f;
		_growthFlashPulse = 0f;
		_growthFlashTime = 99f;
		_announcementDimmed = false;
		_depleting = false;
		Removed = false;
	}

	/// <summary>公告聚焦期间压低非目标禁地的视觉权重，不改动阵营色本身。</summary>
	public void SetAnnouncementDim(bool dim) {
		if (_announcementDimmed == dim) return;
		_announcementDimmed = dim;
	}

	/// <summary>进度环闪烁衰减（对应原 _Process）。仅在未暂停的渲染帧由宿主调用。</summary>
	internal void Tick(float dt) {
		if (_growthFlashPulse <= 0f) return;
		_growthFlashTime += dt * GrowthFlashDecay;
		if (_growthFlashTime >= 1f) {
			_growthFlashTime = 99f;
			_growthFlashPulse = 0f;
			return;
		}
		_growthFlashPulse = 1f - _growthFlashTime;
	}

	/// <summary>禁地成长进度环：点亮当前刻度并触发一圈常驻弱闪烁（确定性，无随机）。</summary>
	private void RefreshGrowthFlash(float pulse, float elapsed) {
		_growthFlashPulse = pulse;
		_growthFlashTime = elapsed;
	}

	public AnnouncementSubjectSnapshot CreateAnnouncementSubject(AnnouncementRole role = AnnouncementRole.Ruin, string displayName = null) {
		return new AnnouncementSubjectSnapshot {
			InstanceId = Id,
			Generation = 1,
			EntityGeneration = _growth + 1,
			Name = displayName ?? 名字 ?? "",
			RealmName = "禁地",
			FactionColor = _baseModulate,
			Role = role,
			SnapshotPosition = Position,
			IsBuilding = true
		};
	}

	private static double SafeValue(double? value, double fallback = 0.0) {
		if (value is null) return fallback;
		double v = value.Value;
		if (double.IsNaN(v) || double.IsInfinity(v)) return fallback;
		return v;
	}

	private static double SafeFinite(double value, double fallback = 0.0) {
		return double.IsNaN(value) || double.IsInfinity(value) ? fallback : value;
	}

	public void OnBallEntered(Ball ball) {
		if (ball is null || _depleting || !ball.IsAlive) return;
		if (ball.禁忌) {
			AbsorbForbidden(ball);
			return;
		}
		AbsorbIntruder(ball);
	}

	/// <summary>
	/// 禁忌之球（「无」阵营）吞噬禁地：直接吸走禁地积攒的遗泽增加自身属性（免疫寿命/修为，禁忌属性变更由 Ball 自身规则过滤），
	/// 不触发机缘发球（机缘只由四色武者覆灭禁地时产生）。
	/// </summary>
	private void AbsorbForbidden(Ball ball) {
		if (_depleting) return;
		_depleting = true;
		double aptitude = SafeValue(属性.资质);
		double attack = SafeValue(属性.攻击);
		double life = SafeValue(属性.生命);
		var ruinSnapshot = CreateAnnouncementSubject(AnnouncementRole.Ruin);
		var tabooSnapshot = ball.CreateAnnouncementSubject(AnnouncementRole.Killer);
		string ruinColor = RingModulate.ToHtml();
		DisableAndFree();
		if (aptitude != 0.0) ball.应用属性(设定.属性名.资质, aptitude);
		if (attack != 0.0) ball.应用属性(设定.属性名.攻击, attack);
		if (life > 0.0) {
			int lifeGain = Mathf.Max(Mathf.CeilToInt((float)life), 1);
			ball.应用属性(设定.属性名.生命上限, lifeGain);
			ball.应用属性(设定.属性名.生命, lifeGain);
		}
		// 合并为一条带公告的日志，并展示吞噬后禁忌之球的属性（不再单独写重复日志）。
		GlData.Announce(
			$"[color={ruinColor}][b]【{名字}】[/b][/color]之禁地被[color={ball.BodyColor.ToHtml()}][b]【{ball.名字}·禁忌】[/b][/color]吞噬，尽收其遗泽！\n[font_size=18]{ball.FormatTabooAttributes()}[/font_size]",
			AnnouncementKind.RuinDestroyed, ruinSnapshot, tabooSnapshot);
	}

	private void AbsorbIntruder(Ball ball) {
		float lifePenalty = Mathf.CeilToInt(ball.生命上限 * 0.01f + SafeValue(属性.生命, 1.0) * SafeValue(属性.攻击, 1.0));
		// 吞噬精魄按闯入者「原身」结算，避免把本次临时分给闯入者的遗泽又加回禁地（否则每轮近似×1.5 指数膨胀）。
		double ballAptitudeBefore = SafeFinite(ball.资质);
		double ballCultivationBefore = SafeFinite(ball.修为);
		double ballTotalBefore = SafeFinite(ball.总修为);
		bool willBeConsumed = ball.生命 <= (int)Mathf.Ceil(lifePenalty);
		// 若闯入者将被吸死，不向其分配半数遗泽（精魄直接被禁地吞噬）；否则先抽走半数遗泽再受罚。
		if (!willBeConsumed) {
			if (SafeValue(属性.资质) != 0.0) ball.应用属性(设定.属性名.资质, SafeValue(属性.资质) * 0.5);
			if (SafeValue(属性.修为) != 0.0) ball.应用属性(设定.属性名.修为, SafeValue(属性.修为) * 0.5);
			if (SafeValue(属性.攻击) != 0.0) ball.应用属性(设定.属性名.攻击, SafeValue(属性.攻击) * 0.15);
		}
		if (lifePenalty != 0f) ball.应用属性(设定.属性名.生命, -lifePenalty);

		if (ball.生命 > 0) {
			// 闯入但未陨落：禁地覆灭（公告与日志合并为一条）；每次禁地覆灭机缘发球区投一颗球（携带遗泽快照）。
			_depleting = true;
			var ruinSnapshot = CreateAnnouncementSubject(AnnouncementRole.Ruin);
			var ballSnapshot = ball.CreateAnnouncementSubject(AnnouncementRole.Killer);
			string ruinColor = RingModulate.ToHtml();
			DisableAndFree();
			// 覆灭禁地的奖励：闯入者修为上限减少 2%，上限更低意味着突破门槛更低、更易突破（向上取整，至少 1，保底保留 1 点上限）。
			double capBefore = ball.修为上限;
			int capLoss = ball.禁忌 ? 0 : Mathf.CeilToInt((float)(capBefore * 0.02));
			capLoss = Mathf.Clamp(capLoss, 0, Mathf.Max(ball.修为上限 - 1, 0));
			if (capLoss > 0) ball.应用属性(设定.属性名.修为上限, -capLoss);
			GlData.Announce(
				$"[color={ruinColor}][b]【{名字}】[/b][/color]之禁地被 [color={ball.BodyColor.ToHtml()}][b]{ball.名字}【{ball.RealmName}】[/b][/color]覆灭",
				AnnouncementKind.RuinDestroyed, ruinSnapshot, ballSnapshot);
			var legacy = new GlData.RuinLegacySnapshot {
				Name = 名字 ?? "",
				Growth = _growth,
				Aptitude = SafeValue(属性.资质),
				Cultivation = SafeValue(属性.修为),
				Life = SafeValue(属性.生命),
				Attack = SafeValue(属性.攻击),
				Color = RingModulate
			};
			GlData.NotifyRuinCollapsed(legacy);
			return;
		}

		// 武者被禁地吸死：禁地吞噬其精魄成长，首次血祭宣告禁地出世。
		if (ball is null || !ball.IsAlive) return;
		int realm = (int)ball.境界;
		_baseModulate = (_factionModulate + ball.BodyColor) / 2f;
		_factionModulate = _baseModulate;
		double oldAptitude = SafeValue(属性.资质);
		double oldCultivation = SafeValue(属性.修为);
		double oldLife = SafeValue(属性.生命);
		double oldAttack = SafeValue(属性.攻击);
		// 生命/攻击成长按 (realm + 1) 结算，武徒（realm=0）时也能获得一重境界的基础成长。
		int growthRealm = realm + 1;
		属性 = 属性 with {
			资质 = oldAptitude + ballAptitudeBefore * (1.0 + realm * 0.01) * GrowthGainScale,
			修为 = oldCultivation + (ballCultivationBefore * 0.05 * (1.0 + realm * 0.05) + ballTotalBefore * 0.01) * GrowthGainScale,
			生命 = oldLife + ball.生命上限 * 0.05 * (growthRealm * 0.1) * GrowthGainScale,
			攻击 = oldAttack + ball.攻击 * (growthRealm * 0.02) * GrowthGainScale
		};
		_growth = Mathf.Min(_growth + 1, MaxGrowth);
		if (_growth == 1) {
			SquareAlpha = 0.5f;
			Gravity = -5.0f;
			ParticlesEmitting = true;
			ParticlesAmount = 5;
		} else {
			Gravity = Mathf.Max(Gravity - 1.0f, -12.0f);
			ParticlesAmount = Mathf.Min(ParticlesAmount + 2, 37);
		}
		RefreshGrowthFlash(1.0f, 0f);
		ball.死($"陨落于[color={RingModulate.ToHtml()}][b]【{名字}】[/b][/color]之禁地", DeathFxStyle.Ruin, RingModulate);
		if (_growth == 1) {
			VisualFx.Breakthrough(Position, RingModulate);
			string ruinColor = RingModulate.ToHtml();
			// 合并「出世」公告与「吞噬…孕育出世」日志为一条。
			GlData.Announce(
				$"[color={ruinColor}][b]【{名字}】[/b][/color]之禁地吞噬[color={ball.BodyColor.ToHtml()}][b]{ball.名字}【{ball.RealmName}】[/b][/color]，孕育出世了",
				AnnouncementKind.RuinBorn, CreateAnnouncementSubject(AnnouncementRole.Ruin));
		} else if (_growth == MaxGrowth) {
			VisualFx.Breakthrough(Position, RingModulate);
			RuinAvatarDescend();
		}
	}

	/// <summary>成长圆满：禁地化形为灰色禁忌之球降世，并作为事件「禁忌降世」公告。</summary>
	private void RuinAvatarDescend() {
		if (_depleting) return;
		Vector2 pos = Position;
		var inherit = 属性;
		string ruinName = 名字;
		// 禁忌之球沿用禁地（原武者小球）的名字，不再另起随机名。
		DisableAndFree();
		// 宿主在物理步之后调用 OnBallEntered，此处直接向待执行队列投递生成与公告。
		BallWorld.QueueDeferred(() => {
			Ball avatar = Main.SpawnTaboo(pos, inherit, ruinName);
			if (avatar is null) return;
			string avatarColor = avatar.BodyColor.ToHtml();
			var snapshot = avatar.CreateAnnouncementSubject(AnnouncementRole.Ruin);
			GlData.Announce(
				$"[color={RuinAccent.ToHtml()}][b]【{ruinName}】[/b][/color]之禁地吞噬圆满，化形[color={avatarColor}][b]【{avatar.名字}·禁忌】[/b][/color]降世——禁忌降世，与万色为敌！\n[font_size=18]{avatar.FormatTabooAttributes()}[/font_size]",
				AnnouncementKind.RuinAvatar, snapshot);
		});
	}

	private void DisableAndFree() {
		_depleting = true;
		AnnouncementRegistry.MarkGone(Id, 1, Position);
		Removed = true;
	}
}
