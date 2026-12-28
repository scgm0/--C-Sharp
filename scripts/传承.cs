using Godot;

namespace 球武道.scripts;

public partial class 传承 : Area2D {
	private static readonly StringName FillRatioProp = "fill_ratio";
	private static readonly StringName DisabledProp = "disabled";
	private static readonly NodePath TimerPath = "计时";

	public double Duration;
	public 设定.属性值 属性;
	public string 名字;
	public string 身份;
	private int _计时 = 100;
	private MeshInstance2D _meshInstance2D;
	private MeshInstance2D _meshInstance2D2;
	private ShaderMaterial _timerMaterial;
	private Area2D _area2D;
	private CollisionShape2D _collisionShape;
	private CollisionShape2D _areaCollisionShape;
	private GpuParticles2D _particles;
	private bool _depleting;

	private int 计时 {
		get => _计时;
		set {
			_计时 = value;
			if (_timerMaterial is not null) {
				_timerMaterial.SetShaderParameter(FillRatioProp, value / 100.0);
			}
		}
	}

	public override void _Ready() {
		_meshInstance2D = GetNode<MeshInstance2D>("MeshInstance2D");
		_meshInstance2D2 = GetNode<MeshInstance2D>("MeshInstance2D2");
		_timerMaterial = (ShaderMaterial)_meshInstance2D2.Material;
		_area2D = GetNode<Area2D>("Area2D");
		_collisionShape = GetNode<CollisionShape2D>("CollisionShape2D");
		_areaCollisionShape = GetNode<CollisionShape2D>("Area2D/CollisionShape2D");
		_particles = GetNode<GpuParticles2D>("GPUParticles2D");
		Modulate = 设定.阵营[身份];
		var tween = CreateTween();
		tween.TweenProperty(this, TimerPath, 0.0, Duration);
		tween.TweenCallback(Callable.From(OnCountdownFinished));
		BodyEntered += OnBodyEntered;
	}

	private void OnCountdownFinished() {
		身份 = "无";
		_meshInstance2D2.Modulate = Modulate;
		Modulate = new Color(0.8f, 0.8f, 0.8f, 0.5f);
	}

	private void OnBodyEntered(Node body) {
		if (body is not Ball ball || _depleting) return;
		if (ball.身份 == 身份) {
			_depleting = true;
			ball.应用属性(设定.属性名.资质, 属性.资质 ?? 0.0);
			ball.应用属性(设定.属性名.修为, 属性.修为 ?? 0.0);
			ball.应用属性(设定.属性名.生命, Mathf.CeilToInt(ball.生命上限 * 0.1 + (属性.生命 ?? 0.0)));
			VisualFx.Pickup(GlobalPosition, Modulate);
			DisableAndFree();
			return;
		}

		if (身份 != "无") return;
		VisualFx.Pickup(GlobalPosition, ball.BodyColor);
		ball.应用属性(设定.属性名.资质, (属性.资质 ?? 0.0) * 0.5);
		ball.应用属性(设定.属性名.修为, (属性.修为 ?? 0.0) * 0.5);
		ball.应用属性(设定.属性名.伤害, Mathf.Min(属性.伤害 ?? 0.0, ball.伤害 * (1.0 + (int)ball.境界 * 0.1)));
		ball.应用属性(设定.属性名.生命,
			-Mathf.CeilToInt(ball.生命上限 * 0.01 + (属性.生命 ?? 1.0) * (属性.伤害 ?? 1.0)));
		if (ball.生命 > 0) {
			_depleting = true;
			DisableAndFree();
			if (计时 == 0) return;
			GlData.MainLog(
				$"[color={_meshInstance2D.Modulate.ToHtml()}][font_size=21]【{名字}】[/font_size][/color]之禁地被 [color={ball.BodyColor.ToHtml()}][font_size=21]{ball.名字}【{ball.RealmName}】[/font_size][/color]覆灭了",
				true);
			ball.应用属性(设定.属性名.寿命, -Mathf.CeilToInt(ball.寿命 * 0.25 * (计时 / 100.0)));
			return;
		}

		Modulate = (Modulate + ball.BodyColor) / 2f;
		int realm = (int)ball.境界;
		属性 = 属性 with {
			资质 = (属性.资质 ?? 0.0) + ball.资质 * (1.0 + realm * 0.01),
			修为 = (属性.修为 ?? 0.0) + ball.修为 * 0.05 * (1.0 + realm * 0.05) + ball.总修为 * 0.01,
			生命 = (属性.生命 ?? 0.0) + ball.生命上限 * 0.05 * (realm * 0.1),
			伤害 = (属性.伤害 ?? 0.0) + ball.伤害 * (realm * 0.02)
		};
		计时 += 1;

		ball.死($"陨落于[color={_meshInstance2D2.Modulate.ToHtml()}][font_size=21]【{名字}】[/font_size][/color]之禁地");
		if (计时 == 1) {
			_meshInstance2D.Modulate = _meshInstance2D.Modulate with { A = 0.5f };
			_area2D.Gravity = -5;
			_particles.Emitting = true;
			VisualFx.Breakthrough(GlobalPosition, _meshInstance2D2.Modulate);
			GlData.MainLog($"[color={_meshInstance2D2.Modulate.ToHtml()}][font_size=21]【{名字}】[/font_size][/color]之禁地出世了", true);
		} else {
			_area2D.Gravity -= 1;
			_particles.Amount += 2;
		}
	}

	private void DisableAndFree() {
		_collisionShape.SetDeferred(DisabledProp, true);
		_areaCollisionShape.SetDeferred(DisabledProp, true);
		QueueFree();
	}
}
