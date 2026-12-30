using Godot;

namespace 球武道.scripts;

/// <summary>
/// 禁地（传承倒计时归零后由传承转化而来，或出生即禁地）：
/// 独立场景/脚本，四色武者皆可闯入；异阵营闯入被抽走半数资质/修为、限制伤害并损耗生命；
/// 若闯入但未陨落则禁地覆灭（发出「禁地覆灭」公告并通知机缘发球区投球，携带遗泽快照决定小球初始属性）；
/// 若武者被吸死则禁地吞噬精魄成长（阵营色混入、成长值++、引力与粒子增强），首次血祭宣告「禁地出世」；
/// 成长圆满后化形为灰色禁忌之球降世（「禁忌降世」）。
/// 禁忌之球（「无」）吞噬禁地时直接吸走遗泽增加属性，不触发机缘发球。
/// </summary>
public partial class 禁地 : Area2D {
	private static readonly StringName FillRatioProp = "fill_ratio";
	private static readonly StringName DisabledProp = "disabled";
	private static readonly NodePath TimerPath = "计时";
	private static readonly StringName MatureParam = "mature";
	private static readonly StringName GrowthParam = "growth";
	private static readonly StringName WarmTintParam = "warm_tint";
	private static readonly StringName ColdTintParam = "cold_tint";
	private static readonly StringName GrowthProgressParam = "progress";

	private static readonly Color RuinTint = new(0.80f, 0.84f, 0.92f);
	public static readonly Color RuinAccent = new(0.62f, 0.78f, 1.0f, 0.92f);
	/// <summary>禁地所属的「无」阵营（化形后的禁忌之球同属此阵营，彼此也为敌）。</summary>
	public const string RuinIdentity = 设定.禁忌阵营;
	public const int MaxGrowth = 24;
	/// <summary>禁地吞噬精魄的属性成长倍率：整体小幅上调遗泽积累速度。</summary>
	private const double GrowthGainScale = 1.25;
	/// <summary>单个刻度点亮后的常驻高亮衰减速度（每秒衰减量）。</summary>
	private const float GrowthFlashDecay = 1.15f;

	public 设定.属性值 属性;
	public string 名字;
	/// <summary>禁地始终属于独立阵营「禁地/无」。</summary>
	public string 身份 = RuinIdentity;

	/// <summary>禁地吞噬陨落武者成长后的阶段（0=尚未出世）。</summary>
	public int 成长阶段 => _growth;

	private int _计时;
	private MeshInstance2D _meshInstance2D;
	private MeshInstance2D _meshInstance2D2;
	private ShaderMaterial _timerMaterial;
	private MeshInstance2D _auraNode;
	private ShaderMaterial _auraMaterial;
	private MeshInstance2D _growthRingNode;
	private ShaderMaterial _growthRingMaterial;
	private float _growthFlashPulse;
	private float _growthFlashTime = 99f;
	private Area2D _gravityArea;
	private CollisionShape2D _collisionShape;
	private CollisionShape2D _areaCollisionShape;
	private GpuParticles2D _particles;
	private Tween _timerTween;
	private bool _depleting;
	private bool _announcementDimmed;
	private int _growth;
	private Color _baseModulate = RuinTint;
	private Color _factionModulate = RuinAccent;

	/// <summary>公告聚焦期间压低非目标禁地的视觉权重，不改动阵营色本身。</summary>
	public void SetAnnouncementDim(bool dim) {
		if (_announcementDimmed == dim) return;
		_announcementDimmed = dim;
		ApplyModulate();
	}

	private void ApplyModulate() {
		Modulate = _announcementDimmed
			? new Color(_baseModulate.R * 0.62f, _baseModulate.G * 0.64f, _baseModulate.B * 0.70f, _baseModulate.A * 0.82f)
			: _baseModulate;
	}

	private void UpdateTimerVisuals() {
		float fill = _计时 / 100.0f;
		float growthProgress = Mathf.Clamp(_growth / (float)MaxGrowth, 0f, 1f);
		if (_timerMaterial is not null) {
			_timerMaterial.SetShaderParameter(FillRatioProp, fill);
		}
		if (_auraMaterial is not null) {
			_auraMaterial.SetShaderParameter(MatureParam, 1.0f);
			_auraMaterial.SetShaderParameter(GrowthParam, growthProgress);
			_auraMaterial.SetShaderParameter(WarmTintParam, _factionModulate);
		}
		if (_growthRingMaterial is not null) {
			_growthRingMaterial.SetShaderParameter(GrowthProgressParam, growthProgress);
		}
		if (_growthRingNode is not null) {
			bool showRing = !_depleting;
			if (_growthRingNode.Visible != showRing) _growthRingNode.Visible = showRing;
		}
		if (_meshInstance2D2 is not null) {
			_meshInstance2D2.Modulate = new Color(RuinAccent.R, RuinAccent.G, RuinAccent.B, 0.82f);
		}
	}

	/// <summary>禁地成长进度环：点亮当前刻度并触发一圈常驻弱闪烁（确定性，无随机）。</summary>
	private void RefreshGrowthFlash(float pulse, float elapsed) {
		_growthFlashPulse = pulse;
		_growthFlashTime = elapsed;
		if (_growthRingMaterial is not null) {
			_growthRingMaterial.SetShaderParameter("flash_slot", (float)(_growth - 1));
			_growthRingMaterial.SetShaderParameter("flash_pulse", pulse);
		}
		if (pulse > 0f) SetProcess(true);
	}

	public override void _Process(double delta) {
		if (_growthRingMaterial is null) return;
		if (_growthFlashPulse <= 0f) {
			if (_growthFlashTime >= 1f) SetProcess(false);
			return;
		}
		float dt = (float)delta;
		_growthFlashTime += dt * GrowthFlashDecay;
		if (_growthFlashTime >= 1f) {
			_growthFlashTime = 99f;
			_growthFlashPulse = 0f;
			_growthRingMaterial.SetShaderParameter("flash_slot", -1.0f);
			_growthRingMaterial.SetShaderParameter("flash_pulse", 0.0f);
			SetProcess(false);
			return;
		}
		float pulse = 1f - _growthFlashTime;
		_growthFlashPulse = pulse;
		_growthRingMaterial.SetShaderParameter("flash_pulse", pulse);
	}

	public AnnouncementSubjectSnapshot CreateAnnouncementSubject(AnnouncementRole role = AnnouncementRole.Ruin, string displayName = null) {
		return new AnnouncementSubjectSnapshot {
			InstanceId = GetInstanceId(),
			Generation = 1,
			EntityGeneration = _growth + 1,
			Name = displayName ?? 名字 ?? "",
			RealmName = "禁地",
			FactionColor = _baseModulate,
			Role = role,
			SnapshotPosition = GlobalPosition,
			IsBuilding = true
		};
	}

	public override void _Ready() {
		_meshInstance2D = GetNode<MeshInstance2D>("MeshInstance2D");
		_meshInstance2D2 = GetNode<MeshInstance2D>("MeshInstance2D2");
		_timerMaterial = (ShaderMaterial)_meshInstance2D2.Material;
		_auraNode = GetNodeOrNull<MeshInstance2D>("Aura");
		_auraMaterial = _auraNode?.Material as ShaderMaterial;
		_growthRingNode = GetNodeOrNull<MeshInstance2D>("GrowthRing");
		_growthRingMaterial = _growthRingNode?.Material as ShaderMaterial;
		_gravityArea = GetNode<Area2D>("Area2D");
		_collisionShape = GetNode<CollisionShape2D>("CollisionShape2D");
		_areaCollisionShape = GetNode<CollisionShape2D>("Area2D/CollisionShape2D");
		_particles = GetNode<GpuParticles2D>("GPUParticles2D");
		身份 = RuinIdentity;
		_factionModulate = RuinAccent;
		_baseModulate = RuinTint;
		if (_auraMaterial is not null) {
			_auraMaterial.SetShaderParameter(ColdTintParam, RuinAccent);
		}
		// 禁地不再有阵营倒计时环：清晰度/填充直接归零，成长进度由 GrowthRing 呈现。
		_计时 = 0;
		ApplyModulate();
		UpdateTimerVisuals();
		BodyEntered += OnBodyEntered;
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

	private void OnBodyEntered(Node body) {
		if (body is not Ball ball || _depleting) return;
		if (!GodotObject.IsInstanceValid(ball) || ball.已死 || !ball.IsInsideTree()) return;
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
		if (_timerTween is not null && _timerTween.IsValid()) _timerTween.Kill();
		double aptitude = SafeValue(属性.资质);
		double damage = SafeValue(属性.伤害);
		double life = SafeValue(属性.生命);
		var ruinSnapshot = CreateAnnouncementSubject(AnnouncementRole.Ruin);
		var tabooSnapshot = ball.CreateAnnouncementSubject(AnnouncementRole.Killer);
		string ruinColor = _meshInstance2D2.Modulate.ToHtml();
		DisableAndFree();
		if (aptitude != 0.0) ball.应用属性(设定.属性名.资质, aptitude);
		if (damage != 0.0) ball.应用属性(设定.属性名.伤害, damage);
		if (life > 0.0) {
			int lifeGain = Mathf.Max(Mathf.CeilToInt((float)life), 1);
			ball.应用属性(设定.属性名.生命上限, lifeGain);
			ball.应用属性(设定.属性名.生命, lifeGain);
		}
		if (life > 0.0 || aptitude != 0.0 || damage != 0.0) {
			GlData.MainLog($"[color={ball.BodyColor.ToHtml()}][font_size=21]{ball.名字}【{ball.RealmName}】[/font_size][/color]吞噬了[color={ruinColor}][font_size=21]【{名字}】[/font_size][/color]之禁地，尽收其遗泽", false);
		}
		GlData.Announce(
			$"[color={ruinColor}][font_size=21]【{名字}】[/font_size][/color]之禁地被[color={ball.BodyColor.ToHtml()}][font_size=21]【{ball.名字}·禁忌】[/font_size][/color]吞噬",
			AnnouncementKind.RuinDestroyed, ruinSnapshot, tabooSnapshot);
	}

	private void AbsorbIntruder(Ball ball) {
		float lifePenalty = Mathf.CeilToInt(ball.生命上限 * 0.01f + SafeValue(属性.生命, 1.0) * SafeValue(属性.伤害, 1.0));
		// 吞噬精魄按闯入者「原身」结算，避免把本次临时分给闯入者的遗泽又加回禁地（否则每轮近似×1.5 指数膨胀）。
		double ballAptitudeBefore = SafeFinite(ball.资质);
		double ballCultivationBefore = SafeFinite(ball.修为);
		double ballTotalBefore = SafeFinite(ball.总修为);
		bool willBeConsumed = ball.生命 <= (int)Mathf.Ceil(lifePenalty);
		// 若闯入者将被吸死，不向其分配半数遗泽（精魄直接被禁地吞噬）；否则先抽走半数遗泽再受罚。
		if (!willBeConsumed) {
			if (SafeValue(属性.资质) != 0.0) ball.应用属性(设定.属性名.资质, SafeValue(属性.资质) * 0.5);
			if (SafeValue(属性.修为) != 0.0) ball.应用属性(设定.属性名.修为, SafeValue(属性.修为) * 0.5);
		}
		if (SafeValue(属性.伤害) > 0.0) {
			// 原始规则：遗泽伤害作为上限，将闯入者伤害重设为不高于该值（而不是继续叠加）。
			float cappedDamage = Mathf.Min((float)SafeValue(属性.伤害), (float)(ball.伤害 * (1.0 + (int)ball.境界 * 0.1)));
			double damageDelta = cappedDamage - ball.伤害;
			if (damageDelta != 0.0) ball.应用属性(设定.属性名.伤害, damageDelta);
		}
		if (lifePenalty != 0f) ball.应用属性(设定.属性名.生命, -lifePenalty);

		if (ball.生命 > 0) {
			// 闯入但未陨落：禁地覆灭（公告与日志必发）；每次禁地覆灭机缘发球区投一颗球（携带遗泽快照）。
			_depleting = true;
			if (_timerTween is not null && _timerTween.IsValid()) _timerTween.Kill();
			var ruinSnapshot = CreateAnnouncementSubject(AnnouncementRole.Ruin);
			var ballSnapshot = ball.CreateAnnouncementSubject(AnnouncementRole.Killer);
			string ruinColor = _meshInstance2D2.Modulate.ToHtml();
			DisableAndFree();
			GlData.Announce(
				$"[color={ruinColor}][font_size=21]【{名字}】[/font_size][/color]之禁地被 [color={ball.BodyColor.ToHtml()}][font_size=21]{ball.名字}【{ball.RealmName}】[/font_size][/color]覆灭了",
				AnnouncementKind.RuinDestroyed, ruinSnapshot, ballSnapshot);
			GlData.MainLog(
				$"[color={ball.BodyColor.ToHtml()}][font_size=21]{ball.名字}【{ball.RealmName}】[/font_size][/color]覆灭了[color={ruinColor}][font_size=21]【{名字}】[/font_size][/color]之禁地",
				false);
			var legacy = new GlData.RuinLegacySnapshot {
				Name = 名字 ?? "",
				Growth = _growth,
				Aptitude = SafeValue(属性.资质),
				Cultivation = SafeValue(属性.修为),
				Life = SafeValue(属性.生命),
				Damage = SafeValue(属性.伤害),
				Color = _meshInstance2D2.Modulate
			};
			GlData.NotifyRuinCollapsed(legacy);
			return;
		}

		// 武者被禁地吸死：禁地吞噬其精魄成长，首次血祭宣告禁地出世。
		if (!GodotObject.IsInstanceValid(ball)) return;
		int realm = (int)ball.境界;
		_baseModulate = (_factionModulate + ball.BodyColor) / 2f;
		_factionModulate = _baseModulate;
		ApplyModulate();
		double oldAptitude = SafeValue(属性.资质);
		double oldCultivation = SafeValue(属性.修为);
		double oldLife = SafeValue(属性.生命);
		double oldDamage = SafeValue(属性.伤害);
		// 生命/伤害成长按 (realm + 1) 结算，武徒（realm=0）时也能获得一重境界的基础成长。
		int growthRealm = realm + 1;
		属性 = 属性 with {
			资质 = oldAptitude + ballAptitudeBefore * (1.0 + realm * 0.01) * GrowthGainScale,
			修为 = oldCultivation + (ballCultivationBefore * 0.05 * (1.0 + realm * 0.05) + ballTotalBefore * 0.01) * GrowthGainScale,
			生命 = oldLife + ball.生命上限 * 0.05 * (growthRealm * 0.1) * GrowthGainScale,
			伤害 = oldDamage + ball.伤害 * (growthRealm * 0.02) * GrowthGainScale
		};
		_growth = Mathf.Min(_growth + 1, MaxGrowth);
		if (_growth == 1) {
			_meshInstance2D.Modulate = _meshInstance2D.Modulate with { A = 0.5f };
			_gravityArea.Gravity = -5.0f;
			_particles.Emitting = true;
		} else {
			_gravityArea.Gravity = Mathf.Max(_gravityArea.Gravity - 1.0f, -12.0f);
			_particles.Amount = Mathf.Min(_particles.Amount + 2, 37);
		}
		RefreshGrowthFlash(1.0f, 0f);
		ball.死($"陨落于[color={_meshInstance2D2.Modulate.ToHtml()}][font_size=21]【{名字}】[/font_size][/color]之禁地", DeathFxStyle.Ruin, _meshInstance2D2.Modulate);
		UpdateTimerVisuals();
		if (_growth == 1) {
			VisualFx.Breakthrough(GlobalPosition, _meshInstance2D2.Modulate);
			string ruinColor = _meshInstance2D2.Modulate.ToHtml();
			GlData.Announce(
				$"[color={ruinColor}][font_size=21]【{名字}】[/font_size][/color]之禁地出世了",
				AnnouncementKind.RuinBorn, CreateAnnouncementSubject(AnnouncementRole.Ruin));
			GlData.MainLog(
				$"[color={ruinColor}][font_size=21]【{名字}】[/font_size][/color]之禁地吞噬[color={ball.BodyColor.ToHtml()}][font_size=21]{ball.名字}【{ball.RealmName}】[/font_size][/color]，孕育出世",
				false);
		} else if (_growth == MaxGrowth) {
			VisualFx.Breakthrough(GlobalPosition, _meshInstance2D2.Modulate);
			string ruinColor = _meshInstance2D2.Modulate.ToHtml();
			GlData.MainLog($"[color={ruinColor}][font_size=21]【{名字}】[/font_size][/color]之禁地吞噬圆满了", false);
			RuinAvatarDescend();
		}
	}

	/// <summary>成长圆满：禁地化形为灰色禁忌之球降世，并作为事件「禁忌降世」公告。</summary>
	private void RuinAvatarDescend() {
		if (_depleting) return;
		_depleting = true;
		Vector2 pos = GlobalPosition;
		var inherit = 属性;
		Ball avatar = Main.SpawnTaboo(pos, inherit);
		if (avatar is null) {
			_depleting = false;
			return;
		}
		Node parent = GetParent();
		string ruinName = 名字;
		DisableAndFree();
		// 物理 BodyEntered 回调内不能直接 AddChild 带碰撞体的 RigidBody2D（flushing_queries 报错），必须延迟入树。
		Callable.From(() => {
			if (!GodotObject.IsInstanceValid(avatar)) return;
			if (GodotObject.IsInstanceValid(parent) && parent.IsInsideTree() && avatar.GetParent() is null) {
				if (parent is Node2D parent2D) avatar.Position = parent2D.ToLocal(pos);
				parent.AddChild(avatar);
				avatar.GlobalPosition = pos;
				avatar.ResetPhysicsInterpolation();
			}
			if (avatar.GetParent() is null) {
				avatar.QueueFree();
				return;
			}
			string avatarColor = avatar.BodyColor.ToHtml();
			var snapshot = avatar.CreateAnnouncementSubject(AnnouncementRole.Ruin);
			GlData.Announce(
				$"[color={avatarColor}][font_size=21]【{avatar.名字}】[/font_size][/color]化为灰色禁忌之球——禁忌降世，与万色为敌！",
				AnnouncementKind.RuinAvatar, snapshot);
			GlData.MainLog(
				$"[color={RuinAccent.ToHtml()}][font_size=21]【{ruinName}】[/font_size][/color]之禁地吞噬圆满，化形[color={avatarColor}][font_size=21]【{avatar.名字}·禁忌】[/font_size][/color]降世",
				false);
		}).CallDeferred();
	}

	private void DisableAndFree() {
		_depleting = true;
		if (_timerTween is not null && _timerTween.IsValid()) _timerTween.Kill();
		if (IsInsideTree()) {
			AnnouncementRegistry.MarkGone(GetInstanceId(), 1, GlobalPosition);
		}
		SetDeferred(DisabledProp, true);
		if (_collisionShape is not null) _collisionShape.SetDeferred(DisabledProp, true);
		if (_areaCollisionShape is not null) _areaCollisionShape.SetDeferred(DisabledProp, true);
		if (_particles is not null) _particles.Emitting = false;
		QueueFree();
	}
}
