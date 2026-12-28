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
	private static readonly StringName FontOutlineColorProp = "font_outline_color";
	private static readonly StringName SleepingProp = "sleeping";
	private static readonly StringName FreezeProp = "freeze";
	private static readonly StringName DisabledProp = "disabled";
	private static readonly StringName TipTimeParam = "tip_time";
	private static readonly StringName TipStartParam = "start_time";
	private static readonly StringName TipDirectionParam = "direction";
	private static readonly StringName GlowFxTimeParam = "fx_time";
	private static readonly StringName GlowHitStartParam = "hit_start";
	private static readonly Dictionary<string, Theme> TipThemes = new(4);
	private static readonly Dictionary<string, Stack<Ball>> Pool = new(4);
	private static readonly string[] RealmNames = Enum.GetNames<设定.境界>();
	private static readonly Color TipGainColor = new(0.98f, 0.84f, 0.48f);
	private static readonly Color TipLifeGainColor = new(0.58f, 0.92f, 0.66f);
	private static readonly Color TipLossColor = new(1.0f, 0.48f, 0.46f);
	private static ShaderMaterial _tipMaterial;
	private static ShaderMaterial _glowMaterial;
	private static QuadMesh _glowQuad;
	private static float _tipClock;
	private const float GlowQuadSize = 84f;
	private const string TipShaderCode = """
shader_type canvas_item;

uniform float tip_time = 0.0;
instance uniform float start_time = 0.0;
instance uniform float direction = 1.0;

void vertex() {
	float progress = clamp((tip_time - start_time) / 1.5, 0.0, 1.0);
	VERTEX.y += direction * 75.0 * progress;
}

void fragment() {
	float elapsed = tip_time - start_time;
	float alpha = clamp((1.5 - elapsed) / 0.5, 0.0, 1.0);
	COLOR.a *= alpha;
}
""";
	private const double TipInterval = 0.4;
	private const int TipFontSize = 16;
	private const int TipOutlineSize = 10;
	private const float TipBoxLeft = -23f;
	private const float TipBoxWidth = 46f;
	private const float TipBoxHeight = 26f;

	private Theme _tipTheme;
	private readonly Queue<TipEntry> _tipUpPool = new(8);
	private readonly Queue<TipEntry> _tipDownPool = new(8);
	private readonly Queue<TipRequest> _tip0S = new(8);
	private readonly Queue<TipRequest> _tip1S = new(8);
	private double _tip0Cooldown;
	private double _tip1Cooldown;

	private readonly struct TipRequest(string text, bool positive, Color tint) {
		public readonly string Text = text;
		public readonly bool Positive = positive;
		public readonly Color Tint = tint;
	}

	private sealed class TipEntry {
		public Label Label;
		public Tween Tween;
		public bool Positive;
		public string LastText = "";
		public Color LastColor;
	}
	private readonly List<string> _deathAnnouncements = [with(capacity: 2)];
	private Label _realmLabel;
	private Label _ageLabel;
	private Label _nameLabel;
	private MeshInstance2D _glow;
	private ShaderMaterial _healthMaterial;
	private ShaderMaterial _cultivationMaterial;
	private CollisionShape2D _collisionShape;
	private string _ageGroupText = "";
	private string _colorHtml = "";
	private bool _inheritedCreated;
	private bool _born;
	private int _realmStyle = -1;
	private float _cultivationFill = -1f;

	[Export] public int 累计修为;
	[Export] public string 名字;
	[Export] public string 身份;
	[Export] public int 修为上限 = 120;
	public bool 已死;
	[Export] public double 资质 = 0.1;
	public double 伤害 = 1.0;

	public int 击杀数 {
		get => field;
		set {
			field = value;
			if (field == 0) return;
			if (field % 5 == 0) {
				应用属性(设定.属性名.修为上限, Mathf.CeilToInt(修为上限 * 0.1));
			}

			if (field % 10 != 0) return;
			应用属性(设定.属性名.寿命, -Mathf.CeilToInt(寿命 * 0.1));
			应用属性(设定.属性名.修为, -修为 * 0.1);
			应用属性(设定.属性名.伤害, 0.1 * field * (1.0 + (int)境界 * 0.1));
		}
	}

	public MeshInstance2D Body;
	public Color BodyColor { get; private set; } = Colors.White;
	public string RealmName { get; private set; } = "武徒";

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
			if (_glow is not null) {
				_glow.Scale = Vector2.One * (1.0f + realm * 0.03f);
			}
		}
	}

	[Export]
	public double 修为 {
		get => field;
		set {
			field = Mathf.Snapped(value, 0.1);
			EnsureVisualNodes();
			float fill = 修为上限 > 0 ? (float)(field / 修为上限 * 0.5) : 0f;
			if (Math.Abs(fill - _cultivationFill) >= 0.002f) {
				_cultivationFill = fill;
				_cultivationMaterial.SetShaderParameter(FillRatioProp, fill);
			}
			if (field > 修为上限) {
				突破();
			}
		}
	}

	public double 总修为 { get => 累计修为 + 修为; }

	public int 寿命 {
		get => field;
		set {
			field = value;
			UpdateAgeLabel();
			if (年龄 < field) return;
			if (已死 || _inheritedCreated) return;
			_inheritedCreated = true;
			死("寿尽而亡");
			CreateInheritance(true);
		}
	} = 80;

	public int 年龄 {
		get => field;
		set {
			field = value;
			UpdateAgeLabel();
			if (field < 寿命) return;
			if (已死 || _inheritedCreated) return;
			_inheritedCreated = true;
			死("寿尽而亡");
			CreateInheritance(false);
		}
	}

	public int 生命上限 {
		get => field;
		set {
			field = value;
			EnsureVisualNodes();
			_healthMaterial.SetShaderParameter(FillRatioProp, field > 0 ? (double)生命 / field * 0.5 : 0.0);
		}
	} = 100;

	public int 生命 {
		get => field;
		set {
			field = Mathf.Min(value, 生命上限);
			EnsureVisualNodes();
			_healthMaterial.SetShaderParameter(FillRatioProp, 生命上限 > 0 ? (double)field / 生命上限 * 0.5 : 0.0);
		}
	} = 100;

	private void EnsureVisualNodes() {
		if (_realmLabel is not null) return;
		_realmLabel = GetNode<Label>("%境界");
		_ageLabel = GetNode<Label>("%年龄");
		_nameLabel = GetNode<Label>("%名字");
		_cultivationMaterial = (ShaderMaterial)GetNode<MeshInstance2D>("%修为").Material;
		_healthMaterial = (ShaderMaterial)GetNode<MeshInstance2D>("%生命").Material;
	}

	private void UpdateAgeLabel() {
		string group = GlData.GetAgeGroup(年龄, 寿命);
		if (group == _ageGroupText) return;
		_ageGroupText = group;
		EnsureVisualNodes();
		_ageLabel.Text = group;
	}

	private string ColorHtml {
		get {
			if (_colorHtml.Length == 0) {
				_colorHtml = BodyColor.ToHtml();
			}
			return _colorHtml;
		}
	}

	public override void _Ready() {
		Body = GetNode<MeshInstance2D>("Body");
		BodyColor = 设定.阵营[身份];
		Body.Modulate = BodyColor;
		_colorHtml = BodyColor.ToHtml();
		CreateGlow();
		EnsureVisualNodes();
		UpdateAgeLabel();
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

	private void HitFeedback(Ball 敌人) {
		var contact = (GlobalPosition + 敌人.GlobalPosition) * 0.5f;
		var color = BodyColor.Lerp(敌人.BodyColor, 0.5f).Lightened(0.2f);
		VisualFx.Hit(contact, color);
		PlayGlowPulse();
		敌人.PlayGlowPulse();
	}

	private void OnBodyEntered(Node body) {
		if (已死 || body is not Ball 敌人 || 敌人.已死) return;
		if (身份 == 敌人.身份) return;
		var 速度 = LinearVelocity.Length() * (1.0 + Mass * 0.2);
		var 敌速 = 敌人.LinearVelocity.Length() * (1.0 + 敌人.Mass * 0.2);
		if (速度 > 敌速) {
			HitFeedback(敌人);
			攻击(敌人);
			敌人.攻击(this);
			return;
		}

		if (速度.Equals(敌速) && (int)境界 > (int)敌人.境界) {
			HitFeedback(敌人);
			攻击(敌人);
			敌人.攻击(this);
			return;
		}

		if (速度.Equals(敌速) && (int)境界 == (int)敌人.境界) {
			HitFeedback(敌人);
			攻击(敌人);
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
		if (_tip0Cooldown > 0) _tip0Cooldown -= delta;
		if (_tip1Cooldown > 0) _tip1Cooldown -= delta;

		if (_tip0S.Count > 0 && _tip0Cooldown <= 0) {
			ShowTip(_tip0S.Dequeue());
			_tip0Cooldown = TipInterval;
		}

		if (_tip1S.Count > 0 && _tip1Cooldown <= 0) {
			ShowTip(_tip1S.Dequeue());
			_tip1Cooldown = TipInterval;
		}

		if (_tip0S.Count == 0 && _tip1S.Count == 0 && _tip0Cooldown <= 0 && _tip1Cooldown <= 0) {
			SetPhysicsProcess(false);
		}
	}

	private void ClearPendingTips() {
		_tip0S.Clear();
		_tip1S.Clear();
	}

	public void 过月() { 修为 += 资质; }

	public void 过年() { 年龄 += 1; }

	private void 攻击(Ball 敌人) {
		if (已死 || 敌人.已死) return;
		var 攻击力 = Mathf.CeilToInt(15 * ((int)境界 * 1.25 + 1.0) * 伤害);
		var 收获 = Mathf.Min(Mathf.Min(
				Mathf.Snapped(敌人.修为上限 * 0.05 * (1.0 - (int)境界 * 0.05) * (1.0 + 资质 / (1.0 + (int)境界 * 0.1)), 0.1),
				攻击力 * (1.0 + 资质 + (int)境界 * 0.1)),
			敌人.修为上限 * (1.0 + (int)境界 * 0.1) * (敌人.资质 / (int)境界));
		敌人.应用属性(设定.属性名.生命, -攻击力);
		应用属性(设定.属性名.修为, 收获);
		if (敌人.生命 > 0) return;

		敌人.死(this);

		击杀数++;

		var x = 敌人.修为上限 * 0.1;

		if (境界 <= 敌人.境界) {
			x += 敌人.累计修为 * 0.05;
			x += GD.RandRange(敌人.修为 * 0.7, 敌人.修为);
			x *= 1 + (敌人.境界 - 境界) * 0.1;
			应用属性(设定.属性名.资质,
				Mathf.Snapped(Mathf.Max(敌人.资质 * 0.75 * (1.0 + (int)敌人.境界 * 0.1), 0.1), 0.1));
		} else {
			x += 敌人.累计修为 * 0.05 / (境界 - 敌人.境界 + 1);
			x += (1 / (double)(境界 - 敌人.境界)) * GD.RandRange(敌人.修为 * 0.5, 敌人.修为 * 0.8);
			应用属性(设定.属性名.资质,
				Mathf.Snapped(Mathf.Max(敌人.资质 * 0.5 / (境界 - 敌人.境界 + 1), 0.1), 0.1));
		}

		应用属性(设定.属性名.修为, Mathf.Snapped(x, 0.1));
	}

	private void 死(Ball 敌人) {
		if (敌人 == this || 已死) return;
		死($"被 [color={敌人.ColorHtml}][font_size=21]{敌人.名字}【{敌人.RealmName}】[/font_size][/color]杀死了");
	}

	public void 死(string 死因 = "") {
		if (已死) return;
		已死 = true;
		RemoveFromGroup("武者");
		RemoveFromGroup(身份);
		GlData.UnregisterBall(this);
		ClearPendingTips();
		SetPhysicsProcess(false);
		Body.Visible = false;
		OnDeath(死因);
		EmitSignal(SignalName.死亡事件, 死因);
		SetDeferred(SleepingProp, true);
		SetDeferred(FreezeProp, true);
		_collisionShape ??= GetNode<CollisionShape2D>("CollisionShape2D");
		_collisionShape.SetDeferred(DisabledProp, true);
		FreeAfterDelay();
	}

	private void OnDeath(string 死因) {
		if (IsInsideTree()) {
			VisualFx.Death(GlobalPosition, BodyColor);
		}
		var par = GlData.Particles.Instantiate<GpuParticles2D>();
		par.Emitting = true;
		par.Modulate = BodyColor.Lightened(0.15f);
		par.GlobalPosition = GlobalPosition;
		par.Lifetime *= Engine.TimeScale;
		AddSibling(par);
		GlData.MainLog($"[color={ColorHtml}][font_size=21]{名字}【{RealmName}】[/font_size][/color]{死因}：享年{年龄}岁");
		foreach (string prefix in _deathAnnouncements) {
			GlData.MainLog($"{prefix}{死因}", true);
		}
	}

	private async void FreeAfterDelay() {
		await ToSignal(GetTree().CreateTimer(2, processAlways: false), Timer.SignalName.Timeout);
		if (GodotObject.IsInstanceValid(this) && !IsQueuedForDeletion()) {
			Visible = false;
			ReturnToPool(this);
		}
	}

	private void CreateInheritance(bool multiplyDamage) {
		var parent = GetParent();
		if (parent is null) return;
		Vector2 pos = GlobalPosition;
		var cc = GlData.Inherited.Instantiate<传承>();
		cc.名字 = 名字;
		cc.身份 = 身份;
		int realm = (int)境界;
		double factor = 1.0 + realm * 0.1;
		cc.属性 = new() {
			资质 = 资质 * factor,
			修为 = 总修为 * 0.25 * factor,
			生命 = (生命 * 0.5 + 生命上限 * 0.1) * factor,
			伤害 = multiplyDamage ? 伤害 * factor : 伤害
		};
		cc.Duration = 寿命 * (1.0 + realm * 0.2) * 0.5;
		Callable.From(() => {
			if (!GodotObject.IsInstanceValid(cc)) return;
			if (!GodotObject.IsInstanceValid(parent) || !parent.IsInsideTree()) {
				cc.Free();
				return;
			}
			if (cc.GetParent() is not null) return;
			parent.AddChild(cc);
			cc.GlobalPosition = pos;
		}).CallDeferred();
	}

	private void 突破() {
		if (已死 || 境界 == 设定.境界.武圣) return;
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
		GlData.MainLog(
			$"[color={ColorHtml}][font_size=21]{名字}[/font_size][/color] 突破了[color={ColorHtml}][font_size=21]【{RealmName}】[/font_size][/color]：寿命【{年龄}/{寿命}】生命【{生命}/{生命上限}】修为【{修为 - old修为上限:F1}/{修为上限}】资质【{资质:F1}】伤害【{伤害:F1}】");
		修为 -= old修为上限;
		if (!GlData.境界组.TryAdd(境界, true)) return;
		var 属性 = new 设定.属性值 {
			寿命 = (int)(寿命 * 0.2),
			生命 = (int)(生命上限 * 0.1),
			资质 = 0.3 * (1.0 + (int)境界 * 0.1) + (int)境界 * 0.1,
			伤害 = 0.1 + (int)境界 * 0.02
		};
		GlData.MainLog(
			$"[color={ColorHtml}][font_size=21]【{名字}】[/font_size][/color]率先突破到[color={ColorHtml}][font_size=21]【{RealmName}】[/font_size][/color]\n寿命 +{属性.寿命} 生命 +{属性.生命} 资质 +{属性.资质:F1} 伤害 +{属性.伤害:F1}",
			true);
		应用属性(设定.属性名.寿命, 属性.寿命.Value);
		应用属性(设定.属性名.生命, 属性.生命.Value);
		应用属性(设定.属性名.资质, 属性.资质.Value);
		应用属性(设定.属性名.伤害, 属性.伤害.Value);

		var x = $"[color={ColorHtml}][font_size=21]【{RealmName}】[/font_size][/color]开道者[color={ColorHtml}][font_size=21]【{名字}】[/font_size][/color]";
		_deathAnnouncements.Add(x);
	}

	private void AddTip(string text, bool 正负, Color tint) {
		if (已死) return;
		if (!正负) {
			_tip0S.Enqueue(new TipRequest(text, false, tint));
		} else {
			_tip1S.Enqueue(new TipRequest(text, true, tint));
		}
		SetPhysicsProcess(true);
	}

	/// <summary>推进提示与光晕着色器时钟（主循环每帧调用一次）。</summary>
	public static void TickTips(double delta) {
		_tipClock += (float)delta;
		_tipMaterial?.SetShaderParameter(TipTimeParam, _tipClock);
		_glowMaterial?.SetShaderParameter(GlowFxTimeParam, _tipClock);
	}

	public static Ball TakeFromPool(string identity) {
		return Pool.TryGetValue(identity, out var pool) && pool.Count > 0 ? pool.Pop() : null;
	}

	public static void ReturnToPool(Ball ball) {
		var identity = ball.身份;
		if (!Pool.TryGetValue(identity, out var pool)) {
			pool = new Stack<Ball>(8);
			Pool[identity] = pool;
		}
		pool.Push(ball);
	}

	public static void ClearPool() {
		Pool.Clear();
	}

	/// <summary>复活池中的旧 Ball 节点，恢复其初始数值与视觉状态。</summary>
	public void ResetForSpawn(string newName) {
		_born = false;
		_inheritedCreated = false;
		ClearPendingTips();
		SetPhysicsProcess(false);
		_deathAnnouncements.Clear();
		已死 = true;
		年龄 = 0;
		寿命 = 80;
		境界 = 设定.境界.武徒;
		修为上限 = 120;
		修为 = 0.0;
		生命上限 = 100;
		生命 = 100;
		击杀数 = 0;
		累计修为 = 0;
		资质 = 0.1;
		伤害 = 1.0;
		名字 = newName;
		_nameLabel ??= GetNode<Label>("%名字");
		_nameLabel.Text = newName;
		Name = newName;
		UpdateAgeLabel();
		Modulate = Colors.White;
		Body.Modulate = BodyColor;
		Body.Visible = true;
		Visible = true;
		_glow?.SetInstanceShaderParameter(GlowHitStartParam, -100f);
		Freeze = false;
		Sleeping = false;
		AngularVelocity = 0;
		Rotation = 0;
		_collisionShape ??= GetNode<CollisionShape2D>("CollisionShape2D");
		_collisionShape.SetDeferred(DisabledProp, false);
		已死 = false;
	}

	private static ShaderMaterial GetTipMaterial() {
		if (_tipMaterial is not null) return _tipMaterial;
		var shader = new Shader { Code = TipShaderCode };
		_tipMaterial = new ShaderMaterial { Shader = shader };
		_tipMaterial.SetShaderParameter(TipTimeParam, _tipClock);
		return _tipMaterial;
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

	private void OnTipFinished(TipEntry entry) {
		entry.Tween.Stop();
		if (entry.Positive) {
			_tipUpPool.Enqueue(entry);
		} else {
			_tipDownPool.Enqueue(entry);
		}
	}

	private TipEntry CreateTipEntry(bool positive) {
		float startY = positive ? 54f : -76f;
		var label = new Label {
			ZIndex = 1,
			Size = new Vector2(TipBoxWidth, TipBoxHeight),
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			Position = new Vector2(TipBoxLeft, startY),
			Theme = _tipTheme,
			Material = GetTipMaterial()
		};
		AddChild(label);
		label.SetInstanceShaderParameter(TipStartParam, _tipClock);
		label.SetInstanceShaderParameter(TipDirectionParam, positive ? 1.0f : -1.0f);

		var entry = new TipEntry { Label = label, Positive = positive };
		var tween = label.CreateTween();
		tween.SetLoops();
		tween.TweenInterval(1.5 * Engine.TimeScale);
		tween.TweenCallback(Callable.From(() => OnTipFinished(entry)));
		tween.Stop();
		entry.Tween = tween;
		return entry;
	}

	private void ShowTip(TipRequest request) {
		var pool = request.Positive ? _tipUpPool : _tipDownPool;
		var entry = pool.Count > 0 ? pool.Dequeue() : CreateTipEntry(request.Positive);
		if (entry.LastText != request.Text) {
			entry.LastText = request.Text;
			entry.Label.Text = request.Text;
		}
		if (entry.LastColor != request.Tint) {
			entry.LastColor = request.Tint;
			entry.Label.AddThemeColorOverride("font_color", request.Tint);
		}
		entry.Label.SetInstanceShaderParameter(TipStartParam, _tipClock);
		entry.Tween.Stop();
		entry.Tween.Play();
	}

	/// <summary>直接应用属性变化（避免经 Godot 信号回环调用自身），同时仍向外部发射属性事件信号。</summary>
	public void 应用属性(设定.属性名 name, double num) {
		if (num != 0) {
			Color tint;
			if (num < 0) {
				tint = TipLossColor;
			} else if (name is 设定.属性名.生命 or 设定.属性名.生命上限 or 设定.属性名.寿命) {
				tint = TipLifeGainColor;
			} else {
				tint = TipGainColor;
			}
			AddTip($"{name} {(num > 0 ? $"+{num:F1}" : num):F1}", num < 0, tint);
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
				case 设定.属性名.伤害:
					伤害 += num;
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
		if (b.伤害 != null) a.伤害 += (double)b.伤害;
	}

	private static void Mul(Ball a, 设定.属性值 b) {
		if (b.寿命 != null) a.寿命 = (int)(a.寿命 * b.寿命);
		if (b.年龄 != null) a.年龄 = (int)(a.年龄 * b.年龄);
		if (b.生命上限 != null) a.生命上限 = (int)(a.生命上限 * b.生命上限);
		if (b.生命 != null) a.生命 = (int)(a.生命 * b.生命);
		if (b.修为上限 != null) a.修为上限 = (int)(a.修为上限 * b.修为上限);
		if (b.修为 != null) a.修为 *= (double)b.修为;
		if (b.资质 != null) a.资质 *= (double)b.资质;
		if (b.伤害 != null) a.伤害 = Mathf.Snapped(a.伤害 * (double)b.伤害, 0.1);
	}
}
