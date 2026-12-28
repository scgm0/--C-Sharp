using System;
using System.Collections.Generic;
using Godot;
using Timer = Godot.Timer;

namespace 球武道.scripts;

public partial class Main : Node2D {
	private static readonly NodePath ModulateAPath = "modulate:a";
	private static readonly StringName BlinkName = "闪烁";
	private static readonly StringName FontColorProp = "font_color";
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

		_introLabel.Text = $"限时 {限时} 年，修为最高者所在的阵营获胜";
		var tween = CreateTween();
		tween.TweenInterval(2);
		tween.TweenProperty(_introLabel, ModulateAPath, 0, 0.5);
		tween.TweenCallback(Callable.From(StartGame));
	}

	public override void _ExitTree() {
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
