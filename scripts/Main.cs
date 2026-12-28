using System;
using System.Collections.Generic;
using Godot;
using Timer = Godot.Timer;

namespace 球武道.scripts;

public partial class Main : Node2D {
	private static readonly NodePath ModulateAPath = "modulate:a";
	private static readonly StringName BlinkName = "闪烁";
	private static readonly StringName FontColorProp = "font_color";
	private static readonly StringName FontSizeProp = "font_size";
	private const double LogInterval = 0.05;

	private readonly Queue<string> _logs = new(64);
	private double _logCooldown;
	private readonly Queue<string> _announcements = new(16);
	private bool _announcement = true;
	private Timer _timerNode;
	private Label _introLabel;
	private ColorRect _introRect;
	private Label _finishLabel;
	private RigidBody2D _opportunityPoint;
	private AnimationPlayer[] _spawnAnims = [];
	private ColorRect _yearProgressFill;
	private const float YearProgressWidth = 318f;

	[Export] public int 限时 = 100;

	public CanvasGroup 地图;
	public RigidBody2D 红出生点;
	public RigidBody2D 黄出生点;
	public RigidBody2D 蓝出生点;
	public RigidBody2D 绿出生点;

	public Label 年月;
	public RichTextLabel 日志;
	public RichTextLabel 公告;
	public 境界榜 境界榜;
	public 杀戮榜 杀戮榜;
	public 资质榜 资质榜;
	public int 月 = 1;
	public int 年;

	public override void _Ready() {
		GlData.ResetSession();
		GlData.Instance.Log += OnSingletonsOnLog;

		年月 = GetNode<Label>("%年月");
		日志 = GetNode<RichTextLabel>("%日志");
		公告 = GetNode<RichTextLabel>("%公告");
		境界榜 = GetNode<境界榜>("%境界榜");
		杀戮榜 = GetNode<杀戮榜>("%杀戮榜");
		资质榜 = GetNode<资质榜>("%资质榜");
		地图 = GetNode<CanvasGroup>("%地图");
		红出生点 = GetNode<RigidBody2D>("%红出生点");
		黄出生点 = GetNode<RigidBody2D>("%黄出生点");
		蓝出生点 = GetNode<RigidBody2D>("%蓝出生点");
		绿出生点 = GetNode<RigidBody2D>("%绿出生点");

		红出生点.Modulate = 设定.阵营["红"];
		黄出生点.Modulate = 设定.阵营["黄"];
		蓝出生点.Modulate = 设定.阵营["蓝"];
		绿出生点.Modulate = 设定.阵营["绿"];

		_timerNode = GetNode<Timer>("Timer");
		_introRect = GetNode<ColorRect>("CanvasLayer2/ColorRect");
		_introLabel = _introRect.GetNode<Label>("Label");
		_finishLabel = GetNode<Label>("CanvasLayer2/Label");
		_opportunityPoint = GetNode<RigidBody2D>("%机缘点");
		_spawnAnims = [
			红出生点.GetNode<AnimationPlayer>("AnimationPlayer"),
			黄出生点.GetNode<AnimationPlayer>("AnimationPlayer"),
			蓝出生点.GetNode<AnimationPlayer>("AnimationPlayer"),
			绿出生点.GetNode<AnimationPlayer>("AnimationPlayer")
		];

		ApplyVisualStyle();
		VisualFx.Init(this);

		_introLabel.Text = $"限时 {限时} 年，修为最高者所在的阵营获胜";
		var tween = CreateTween();
		tween.TweenInterval(2);
		tween.TweenProperty(_introLabel, ModulateAPath, 0, 0.5);
		tween.TweenCallback(Callable.From(StartGame));
	}

	public override void _ExitTree() {
		VisualFx.Shutdown();
		GlData.Instance?.Log -= OnSingletonsOnLog;
	}

	private void StartGame() {
		_introRect.Visible = false;
		红出生点.Freeze = false;
		黄出生点.Freeze = false;
		蓝出生点.Freeze = false;
		绿出生点.Freeze = false;
		_opportunityPoint.Freeze = false;

		for (int i = 0; i < _spawnAnims.Length; i++) {
			_spawnAnims[i].Play(BlinkName);
		}

		_timerNode.Start();
		SpawnFour();
	}

	public override void _Process(double delta) {
		Ball.TickTips(delta);
		VisualFx.Tick(delta);
	}

	private void SpawnFour() {
		SpawnBall("红", 红出生点.GlobalPosition);
		SpawnBall("黄", 黄出生点.GlobalPosition);
		SpawnBall("蓝", 蓝出生点.GlobalPosition);
		SpawnBall("绿", 绿出生点.GlobalPosition);
	}

	private void SpawnBall(string identity, Vector2 pos) {
		var ball = 出生(identity, pos);
		if (ball.GetParent() is null) {
			地图.AddChild(ball);
		}
	}

	public override void _PhysicsProcess(double delta) {
		if (_logCooldown > 0) _logCooldown -= delta;
		if (_logs.Count > 0 && _logCooldown <= 0) {
			日志.AppendText(_logs.Dequeue());
			日志.AppendText("[font_size=6]\n\n[/font_size]");
			_logCooldown = LogInterval;
		}

		if (_announcements.Count == 0 || !_announcement) return;
		_announcement = false;
		公告.Text = _announcements.Dequeue();
		var tween = CreateTween();
		tween.TweenProperty(公告, ModulateAPath, 1.0, 0.5);
		tween.TweenProperty(公告, ModulateAPath, 0.0, 0.2).SetDelay(3);
		tween.TweenCallback(Callable.From(OnAnnouncementFinished));
	}

	private void OnAnnouncementFinished() {
		_announcement = true;
	}

	private void _OnTimerTimeout() {
		月 += 1;
		var balls = GlData.活跃武者;
		int count = balls.Count;
		for (int i = 0; i < count; i++) {
			balls[i].过月();
		}

		if (月 == 13) {
			月 = 1;
			年 += 1;
			for (int i = 0; i < balls.Count; ) {
				var ball = balls[i];
				ball.过年();
				if (i < balls.Count && ReferenceEquals(balls[i], ball)) i++;
			}

			if (年 % 5 == 0) {
				SpawnFour();
			}

			if (年 > 限时) {
				StartEndSequence();
				return;
			}
		}

		境界榜.更新();
		杀戮榜.更新();
		资质榜.更新();

		年月.Text = $"{年}年{月}月";
		if (_yearProgressFill is not null) {
			float progress = Mathf.Clamp(月 / 12f, 0f, 1f);
			_yearProgressFill.Size = new Vector2(YearProgressWidth * progress, 2f);
		}
	}

	private async void StartEndSequence() {
		_timerNode.Stop();
		for (int i = 0; i < _spawnAnims.Length; i++) {
			_spawnAnims[i].Stop();
		}

		Ball one = PrepareEnd();
		if (one is null) return;

		await ToSignal(GetTree().CreateTimer(1.5), Timer.SignalName.Timeout);
		if (!GodotObject.IsInstanceValid(this)) return;
		结束(one);
		if (!OS.HasFeature("movie")) return;
		await ToSignal(GetTree().CreateTimer(5), Timer.SignalName.Timeout);
		if (!GodotObject.IsInstanceValid(this)) return;
		GetTree().Quit();
	}

	private static Ball PrepareEnd() {
		var ranker = new BallRanker();
		ranker.Load(GlData.活跃武者);
		ranker.Sort(CompareFinalBalls);
		var sorted = ranker.Span;
		if (sorted.Length == 0) return null;
		var one = sorted[0];
		for (int i = 0; i < sorted.Length; i++) {
			var ball = sorted[i];
			if (ball.身份 != one.身份) {
				ball.死();
			} else {
				ball.Sleeping = true;
				ball.Freeze = true;
			}
		}
		return one;
	}

	private static int CompareFinalBalls(Ball a, Ball b) {
		int realm = ((int)b.境界).CompareTo((int)a.境界);
		if (realm != 0) return realm;
		double ratioA = a.修为 / a.修为上限;
		double ratioB = b.修为 / b.修为上限;
		return ratioB.CompareTo(ratioA);
	}

	private void 结束(Ball ball) {
		_introRect.Visible = true;
		_finishLabel.AddThemeColorOverride(FontColorProp, ball.BodyColor);
		_finishLabel.Text = $"时辰到，{ball.身份}色胜利！\n名字：{ball.名字}\n境界：{ball.RealmName}\n寿命：{ball.年龄}/{ball.寿命}\n生命：{ball.生命}/{ball.生命上限}\n修为：{ball.修为:F1}/{ball.修为上限}\n资质：{ball.资质:F1}\n伤害：{ball.伤害:F1}\n杀敌：{ball.击杀数}";
	}

	public static Ball 出生(string 身份, Vector2 pos, Ball ball = null) {
		ball ??= Ball.TakeFromPool(身份);
		bool reused = ball is not null;
		if (!reused) {
			ball = GlData.Ball.Instantiate<Ball>();
		}
		string newName = GlData.GetGenerateRandomChineseCharacter();
		Vector2 velocity = new Vector2((float)GD.RandRange(-10.0, 10.0), (float)GD.RandRange(-10.0, 10.0)).Normalized() * 45;
		if (reused) {
			ball.ResetForSpawn(newName);
			ball.GlobalPosition = pos;
			ball.LinearVelocity = velocity;
			// 项目启用了物理插值；隐藏过的池化球瞬移后需重置插值，否则首帧会绘制在旧位置。
			ball.ResetPhysicsInterpolation();
		} else {
			ball.GlobalPosition = pos;
			ball.LinearVelocity = velocity;
			ball.名字 = newName;
			ball.身份 = 身份;
			ball.境界 = 设定.境界.武徒;
			ball.年龄 = 0;
		}
		ball.AddToGroup(身份);
		if (ball.IsNodeReady()) {
			ball.出生();
		} else {
			ball.Ready += ball.出生;
		}
		return ball;
	}

	private void ApplyVisualStyle() {
		var layer = GetNode<CanvasLayer>("CanvasLayer");
		var hud = GetNode<Control>("CanvasLayer/Hud");
		var hudLayer = new CanvasLayer {
			Name = "HudLayer",
			Layer = 1
		};
		AddChild(hudLayer);
		layer.RemoveChild(hud);
		hudLayer.AddChild(hud);
		GetNode<CanvasLayer>("CanvasLayer2").Layer = 2;
		var bg = layer.GetNode<ColorRect>("ColorRect");
		var bgMaterial = new ShaderMaterial {
			Shader = GD.Load<Shader>("res://assets/ui_background.gdshader")
		};
		bgMaterial.SetShaderParameter("vignette_strength", 0.10f);
		bg.Material = bgMaterial;

		var watermark = hud.GetNode<Label>("Label");
		watermark.AddThemeFontSizeOverride(FontSizeProp, 112);
		watermark.AddThemeColorOverride(FontColorProp, new Color(0.82f, 0.74f, 0.58f, 0.03f));

		年月.AnchorLeft = 0f;
		年月.AnchorRight = 0f;
		年月.OffsetLeft = 44f;
		年月.OffsetRight = 380f;
		年月.OffsetTop = 196f;
		年月.OffsetBottom = 250f;
		年月.HorizontalAlignment = HorizontalAlignment.Left;
		年月.VerticalAlignment = VerticalAlignment.Center;
		年月.AddThemeFontSizeOverride(FontSizeProp, 44);
		年月.AddThemeColorOverride(FontColorProp, new Color(0.96f, 0.93f, 0.86f));
		年月.AddThemeColorOverride("font_outline_color", new Color(0.02f, 0.03f, 0.05f, 0.8f));
		年月.AddThemeConstantOverride("outline_size", 2);

		var gold = new Color(0.95f, 0.78f, 0.45f);
		// 左右 HUD 改为贴边平铺的侧栏：无圆角、无投影、无外框，与场地墙体自然相接。
		hudLayer.AddChild(MakePanel(new Vector2(0, 0), new Vector2(420, 1080), new Color(0.026f, 0.036f, 0.060f, 0.93f), Colors.Transparent, 0));
		hudLayer.AddChild(MakePanel(new Vector2(1500, 0), new Vector2(420, 1080), new Color(0.030f, 0.041f, 0.068f, 0.95f), Colors.Transparent, 0));
		hudLayer.AddChild(MakeRect(new Vector2(1524, 525), new Vector2(372, 1), new Color(1f, 1f, 1f, 0.08f)));
		hudLayer.AddChild(MakeRect(new Vector2(46, 262), new Vector2(YearProgressWidth, 2), new Color(1f, 1f, 1f, 0.10f)));
		_yearProgressFill = MakeRect(new Vector2(46, 262), new Vector2(YearProgressWidth * (月 / 12f), 2), new Color(gold.R, gold.G, gold.B, 0.9f));
		hudLayer.AddChild(_yearProgressFill);
		layer.AddChild(CreateAmbientDust());
		hudLayer.MoveChild(hud, hudLayer.GetChildCount() - 1);
		var boards = hud.GetNode<HBoxContainer>("HBoxContainer");
		boards.OffsetLeft = -396f;
		boards.OffsetRight = -24f;
		日志.OffsetLeft = -396f;
		日志.OffsetRight = -24f;

		var staticBody = GetNode<StaticBody2D>("StaticBody2D");
		foreach (Node child in staticBody.GetChildren()) {
			if (child is CollisionShape2D shape && shape.GetChildCount() > 0 && shape.GetChild(0) is MeshInstance2D wall) {
				wall.Modulate = new Color(0.16f, 0.21f, 0.32f, 1f);
			}
		}

		var dateCaption = MakeLabel($"限时 {限时} 年", new Vector2(46, 177), new Vector2(318, 20), 13, new Color(0.68f, 0.74f, 0.84f, 0.85f));
		hud.AddChild(dateCaption);

		var title = MakeLabel("球武道", new Vector2(44, 48), new Vector2(260, 88), 64, new Color(0.96f, 0.92f, 0.84f));
		title.AddThemeColorOverride("font_outline_color", new Color(0.02f, 0.03f, 0.05f, 0.65f));
		title.AddThemeConstantOverride("outline_size", 5);
		hud.AddChild(title);
		hud.AddChild(MakeLabel("— 以球载道 —", new Vector2(46, 132), new Vector2(240, 28), 18, new Color(0.80f, 0.73f, 0.58f, 0.8f)));
		hud.AddChild(MakeRect(new Vector2(46, 170), new Vector2(318, 1), new Color(gold.R, gold.G, gold.B, 0.22f)));
		hud.AddChild(MakeRect(new Vector2(46, 290), new Vector2(318, 1), new Color(1f, 1f, 1f, 0.08f)));
		hud.AddChild(MakeLabel("四象阵营", new Vector2(46, 306), new Vector2(240, 24), 17, new Color(0.62f, 0.68f, 0.80f, 0.85f)));

		string[] factionNames = ["红", "黄", "蓝", "绿"];
		for (int i = 0; i < factionNames.Length; i++) {
			var color = 设定.阵营[factionNames[i]].Lightened(0.08f);
			var row = MakeLabel($"● {factionNames[i]}方", new Vector2(46, 340 + i * 46), new Vector2(260, 34), 26, color);
			row.AddThemeColorOverride("font_outline_color", new Color(0, 0, 0, 0.6f));
			row.AddThemeConstantOverride("outline_size", 3);
			hud.AddChild(row);
		}

		hud.AddChild(MakeRect(new Vector2(46, 532), new Vector2(318, 1), new Color(1f, 1f, 1f, 0.08f)));
		hud.AddChild(MakeLabel("观战指南", new Vector2(46, 548), new Vector2(240, 24), 17, new Color(0.62f, 0.68f, 0.80f, 0.85f)));
		string[] guideLines = ["外环 · 生命   内环 · 修为", "同道相逢，强者夺其修为", "寿尽身死，可留传承", "每逢五载，新武者出世"];
		for (int i = 0; i < guideLines.Length; i++) {
			hud.AddChild(MakeLabel(guideLines[i], new Vector2(46, 584 + i * 32), new Vector2(330, 28), 17, new Color(0.76f, 0.79f, 0.85f, 0.9f)));
		}

		hud.AddChild(MakeRect(new Vector2(46, 948), new Vector2(318, 1), new Color(1f, 1f, 1f, 0.08f)));
		hud.AddChild(MakeLabel("空格 暂停 · R 重启 · Esc 退出", new Vector2(46, 976), new Vector2(330, 26), 14, new Color(0.58f, 0.63f, 0.72f, 0.85f)));
		hud.AddChild(MakeLabel("神麤詭末 · 演武录", new Vector2(46, 1010), new Vector2(330, 24), 14, new Color(0.56f, 0.50f, 0.40f, 0.8f)));

		var seal = MakePanel(new Vector2(318, 50), new Vector2(62, 62), new Color(0.52f, 0.16f, 0.18f, 0.95f), new Color(0.85f, 0.60f, 0.42f, 0.55f), 10);
		hud.AddChild(seal);
		var sealText = new Label {
			Text = "武",
			AnchorRight = 1f,
			AnchorBottom = 1f,
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		sealText.AddThemeFontSizeOverride(FontSizeProp, 38);
		sealText.AddThemeColorOverride(FontColorProp, new Color(0.98f, 0.94f, 0.86f, 0.95f));
		seal.AddChild(sealText);

		hud.AddChild(MakeLabel("江湖纪事", new Vector2(1524, 522), new Vector2(220, 24), 17, new Color(0.80f, 0.74f, 0.62f, 0.85f)));
		StyleBoards();
		StyleLog();
	}

	private static Panel MakePanel(Vector2 position, Vector2 size, Color bgColor, Color borderColor, int radius) {
		var style = new StyleBoxFlat {
			BgColor = bgColor,
			BorderColor = borderColor,
			CornerRadiusTopLeft = radius,
			CornerRadiusTopRight = radius,
			CornerRadiusBottomRight = radius,
			CornerRadiusBottomLeft = radius,
			AntiAliasing = true
		};
		if (borderColor.A > 0f) {
			style.BorderWidthLeft = 1;
			style.BorderWidthTop = 1;
			style.BorderWidthRight = 1;
			style.BorderWidthBottom = 1;
		}
		var panel = new Panel {
			Position = position,
			Size = size,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		panel.AddThemeStyleboxOverride("panel", style);
		return panel;
	}

	private static ColorRect MakeRect(Vector2 position, Vector2 size, Color color) {
		return new ColorRect {
			Position = position,
			Size = size,
			Color = color,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
	}

	private static Label MakeLabel(string text, Vector2 position, Vector2 size, int fontSize, Color color, HorizontalAlignment alignment = HorizontalAlignment.Left) {
		var label = new Label {
			Text = text,
			Position = position,
			Size = size,
			MouseFilter = Control.MouseFilterEnum.Ignore,
			HorizontalAlignment = alignment,
			VerticalAlignment = VerticalAlignment.Center
		};
		label.AddThemeFontSizeOverride(FontSizeProp, fontSize);
		label.AddThemeColorOverride(FontColorProp, color);
		return label;
	}

	private static GpuParticles2D CreateAmbientDust() {
		var gradient = new Gradient {
			Offsets = new[] { 0f, 0.5f, 1f },
			Colors = new[] {
				new Color(0.60f, 0.78f, 1.0f, 0.0f),
				new Color(0.75f, 0.88f, 1.0f, 0.6f),
				new Color(0.60f, 0.78f, 1.0f, 0.0f)
			}
		};
		var material = new ParticleProcessMaterial {
			ParticleFlagDisableZ = true,
			EmissionShape = ParticleProcessMaterial.EmissionShapeEnum.Box,
			EmissionBoxExtents = new Vector3(500f, 510f, 0f),
			Direction = new Vector3(0f, -1f, 0f),
			Spread = 180f,
			InitialVelocityMin = 2f,
			InitialVelocityMax = 7f,
			Gravity = new Vector3(0f, -1.2f, 0f),
			ScaleMin = 0.012f,
			ScaleMax = 0.032f,
			ColorRamp = new GradientTexture1D { Gradient = gradient }
		};
		return new GpuParticles2D {
			Name = "AmbientDust",
			Position = new Vector2(960f, 540f),
			Amount = 24,
			Lifetime = 12f,
			Preprocess = 6f,
			Texture = GD.Load<Texture2D>("res://assets/2d_circle_light.png"),
			Material = new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add },
			ProcessMaterial = material,
			Modulate = new Color(1f, 1f, 1f, 0.28f),
			Emitting = true
		};
	}

	private void StyleBoards() {
		var settings = new LabelSettings {
			Font = ThemeDB.FallbackFont,
			FontSize = 22,
			OutlineSize = 4,
			OutlineColor = new Color(0, 0, 0, 0.85f),
			ShadowSize = 2,
			ShadowOffset = new Vector2(0, 2),
			ShadowColor = new Color(0, 0, 0, 0.35f)
		};
		foreach (var board in new Control[] { 境界榜, 杀戮榜, 资质榜 }) {
			var title = board.GetNode<Label>("Label");
			title.AddThemeFontSizeOverride(FontSizeProp, 31);
			title.AddThemeColorOverride(FontColorProp, new Color(0.95f, 0.92f, 0.84f));
			title.AddThemeColorOverride("font_outline_color", new Color(0.02f, 0.03f, 0.05f, 0.9f));
			title.AddThemeConstantOverride("outline_size", 3);
			for (int i = 1; i <= 10; i++) {
				board.GetNode<Label>($"Label{i}").LabelSettings = settings;
			}
		}
	}

	private void StyleLog() {
		日志.AddThemeColorOverride("default_color", new Color(0.78f, 0.81f, 0.86f));
		日志.AddThemeFontSizeOverride("normal_font_size", 16);
		日志.AddThemeConstantOverride("line_separation", 4);
	}

	private void OnSingletonsOnLog(string text) {
		_logs.Enqueue(text);
	}

	private void OnSingletonsOnLog(string text, bool announcement) {
		if (announcement) {
			text = $"{年}年{月}月：{text}";
			_announcements.Enqueue($"[center]{text.Replace("[font_size=21]", "[font_size=61]")}[/center]");
		}

		OnSingletonsOnLog(text);
	}
}
