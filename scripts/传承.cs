using Godot;

namespace 球武道.scripts;

/// <summary>
/// 传承：武者寿尽时在陨落处以自身修为凝出的遗产（归属其阵营色，带 0..100 倒计时环）。
/// 同阵营武者可安全领取其遗泽；倒计时归零后传承在原地化作无主「禁地」（见 禁地.cs / scenes/禁地.tscn）。
/// </summary>
public partial class 传承 : Area2D {
	private static readonly StringName FillRatioProp = "fill_ratio";
	private static readonly StringName DisabledProp = "disabled";
	private static readonly NodePath TimerPath = "计时";
	private static readonly StringName MatureParam = "mature";
	private static readonly StringName GrowthParam = "growth";
	private static readonly StringName WarmTintParam = "warm_tint";
	private static readonly StringName ColdTintParam = "cold_tint";

	public double Duration;
	public 设定.属性值 属性;
	public string 名字;
	public string 身份;

	/// <summary>当前倒计时进度 0..100（继承期为倒计时环的填充比例）。</summary>
	public int 计时进度 => _计时;

	private int _计时 = 100;
	private MeshInstance2D _meshInstance2D;
	private MeshInstance2D _meshInstance2D2;
	private ShaderMaterial _timerMaterial;
	private MeshInstance2D _auraNode;
	private ShaderMaterial _auraMaterial;
	private CollisionShape2D _collisionShape;
	private CollisionShape2D _areaCollisionShape;
	private GpuParticles2D _particles;
	private Tween _timerTween;
	private bool _depleting;
	private bool _announcementDimmed;
	private bool _convertedToRuin;
	private Color _baseModulate = Colors.White;
	private Color _factionModulate = Colors.White;

	/// <summary>公告聚焦期间压低非目标传承的视觉权重，不改动阵营色本身。</summary>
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

	private int 计时 {
		get => _计时;
		set {
			_计时 = Mathf.Clamp(value, 0, 100);
			UpdateTimerVisuals();
		}
	}

	private void UpdateTimerVisuals() {
		float fill = _计时 / 100.0f;
		if (_timerMaterial is not null) {
			_timerMaterial.SetShaderParameter(FillRatioProp, fill);
		}
		if (_auraMaterial is not null) {
			_auraMaterial.SetShaderParameter(MatureParam, 0.0f);
			_auraMaterial.SetShaderParameter(GrowthParam, 0.0f);
			_auraMaterial.SetShaderParameter(WarmTintParam, _factionModulate);
		}
		if (_meshInstance2D2 is not null) {
			Color tint = _factionModulate.Lightened(0.08f);
			float alpha = 0.78f + 0.22f * (1f - fill);
			_meshInstance2D2.Modulate = new Color(tint.R, tint.G, tint.B, alpha);
		}
	}

	public AnnouncementSubjectSnapshot CreateAnnouncementSubject(AnnouncementRole role = AnnouncementRole.Subject, string displayName = null) {
		return new AnnouncementSubjectSnapshot {
			InstanceId = GetInstanceId(),
			Generation = 1,
			EntityGeneration = 1,
			Name = displayName ?? 名字 ?? "",
			RealmName = "传承",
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
		_collisionShape = GetNode<CollisionShape2D>("CollisionShape2D");
		_areaCollisionShape = GetNode<CollisionShape2D>("Area2D/CollisionShape2D");
		_particles = GetNode<GpuParticles2D>("GPUParticles2D");

		if (!设定.阵营.TryGetValue(身份 ?? "", out _factionModulate)) {
			// 没有合法阵营归属的传承直接视作禁地（避免 KeyNotFound 与不可交互状态）。
			ConvertToRuin();
			return;
		}
		// 禁地独立阵营不进入传承态。
		if (身份 == 设定.禁忌阵营) {
			ConvertToRuin();
			return;
		}
		if (_auraMaterial is not null) {
			_auraMaterial.SetShaderParameter(ColdTintParam, 禁地.RuinAccent);
		}
		if (Duration <= 0.0) {
			ConvertToRuin();
			return;
		}
		_baseModulate = _factionModulate;
		ApplyModulate();
		UpdateTimerVisuals();
		_timerTween = CreateTween();
		_timerTween.TweenProperty(this, TimerPath, 0.0, Duration);
		_timerTween.TweenCallback(Callable.From(OnCountdownFinished));
		BodyEntered += OnBodyEntered;
	}

	private void _EnterRuinState() {
		_baseModulate = 禁地.RuinAccent;
		if (_particles is not null && _particles.Emitting && _particles.ProcessMaterial is ParticleProcessMaterial mat) {
			mat.RadialAccelMin = -120f;
			mat.RadialAccelMax = -120f;
			mat.ScaleMin = 0.035f;
			mat.ScaleMax = 0.075f;
		}
		ApplyModulate();
		UpdateTimerVisuals();
	}

	private void OnCountdownFinished() {
		if (_depleting) return;
		if (_convertedToRuin) return;
		ConvertToRuin();
	}

	private static string FormatAmount(double amount) {
		return Mathf.Abs((float)amount) < 10.0 ? amount.ToString("F1") : Mathf.Round(amount).ToString();
	}

	private static double SafeValue(double? value, double fallback = 0.0) {
		if (value is null) return fallback;
		double v = value.Value;
		if (double.IsNaN(v) || double.IsInfinity(v)) return fallback;
		return v;
	}

	private void OnBodyEntered(Node body) {
		if (body is not Ball ball || _depleting) return;
		if (!GodotObject.IsInstanceValid(ball) || ball.已死 || !ball.IsInsideTree()) return;
		// 只有同阵营武者可安全领取传承；「无」/禁忌之球不会领取四色传承。
		if (ball.身份 != 身份) return;
		ClaimByHeir(ball);
	}

	private void ClaimByHeir(Ball ball) {
		_depleting = true;
		if (_timerTween is not null && _timerTween.IsValid()) _timerTween.Kill();
		double aptitude = SafeValue(属性.资质);
		double cultivation = SafeValue(属性.修为);
		double lifeBonus = Mathf.CeilToInt(ball.生命上限 * 0.1 + SafeValue(属性.生命));
		// 同阵营领取：遗泽完整继承，并额外获得 10% 生命上限的恢复。
		if (aptitude != 0.0) ball.应用属性(设定.属性名.资质, aptitude);
		if (cultivation != 0.0) ball.应用属性(设定.属性名.修为, cultivation);
		if (lifeBonus != 0.0) ball.应用属性(设定.属性名.生命, lifeBonus);
		VisualFx.Pickup(GlobalPosition, _factionModulate);
		// 合并为一条日志并展示领取后继承者的完整属性，避免只显示名字看不到获得内容。
		string gains = $"资质 +{FormatAmount(aptitude)} 修为 +{FormatAmount(cultivation)} 生命 +{lifeBonus}";
		GlData.MainLog(
			$"[color={ball.BodyColor.ToHtml()}][font_size=21]{ball.名字}【{ball.RealmName}】[/font_size][/color]继承了[color={_factionModulate.ToHtml()}][font_size=21]【{名字}】[/font_size][/color]的传承：{gains}\n[font_size=18]{ball.FormatAttributes()}[/font_size]",
			false);
		DisableAndFree();
	}

	/// <summary>倒计时归零：传承原地释放，并在同一位置生成独立场景/脚本的「禁地」。物理回调内不能直接 AddChild，延迟到帧末。</summary>
	private void ConvertToRuin() {
		if (_convertedToRuin || _depleting) return;
		_convertedToRuin = true;
		if (_timerTween is not null && _timerTween.IsValid()) _timerTween.Kill();
		if (IsInsideTree()) {
			AnnouncementRegistry.MarkGone(GetInstanceId(), 1, GlobalPosition);
		}
		Vector2 pos = GlobalPosition;
		var inherit = 属性;
		string ruinName = 名字;
		Node parent = GetParent();
		SetDeferred(DisabledProp, true);
		if (_collisionShape is not null) _collisionShape.SetDeferred(DisabledProp, true);
		if (_areaCollisionShape is not null) _areaCollisionShape.SetDeferred(DisabledProp, true);
		if (_particles is not null) _particles.Emitting = false;
		QueueFree();
		Callable.From(() => {
			if (!GodotObject.IsInstanceValid(parent) || !parent.IsInsideTree()) return;
			var ruin = GlData.Ruin.Instantiate<禁地>();
			if (ruin is null) return;
			ruin.名字 = ruinName;
			ruin.属性 = inherit;
			if (parent is Node2D parent2D) ruin.Position = parent2D.ToLocal(pos);
			parent.AddChild(ruin);
			ruin.GlobalPosition = pos;
			ruin.ResetPhysicsInterpolation();
			GlData.MainLog(
				$"[color={_factionModulate.ToHtml()}][font_size=21]【{ruinName}】[/font_size][/color]的传承倒计时归零，化作无主禁地",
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
