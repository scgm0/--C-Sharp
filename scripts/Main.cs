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
	private readonly List<AnnouncementData> _announcementQueue = new(8);
	private AnnouncementData _currentAnnouncement;
	private AnnouncementMarkerLayer _announcementMarkers;
	private AnnouncementPhase _announcementPhase;
	private double _announcementPhaseTime;
	private const double AnnouncementFadeIn = 0.5;
	private const double AnnouncementHoldBase = 3.0;
	private const double AnnouncementHoldShort = 2.5;
	private const double AnnouncementHoldDense = 1.8;
	private const double AnnouncementHoldVeryDense = 1.4;
	private const double AnnouncementFadeOut = 1.0;
	private const string SpecialRealmName = "武圣";
	private const float FocusZoom = 1.10f;
	private static readonly Vector2 ArenaCenter = new(960f, 540f);
	private static readonly Vector2 ArenaSize = new(1920f, 1080f);
	private enum AnnouncementPhase { Idle, FadeIn, Hold, FadeOut }
	private Camera2D _focusCamera;
	private bool _focusWasActive;
	private bool _focusAtGoal = true;
	private Timer _timerNode;
	private SceneTree _sceneTree;
	private StaticBody2D _gameplayRoot;
	private bool _specialTimePaused;
	private bool _treePausedBeforeSpecial;
	public static bool SpecialTimePauseActive { get; internal set; }
	private Label _introLabel;
	private ColorRect _introRect;
	private Label _finishLabel;
	private RigidBody2D _opportunityPoint;
	private RigidBody2D[] _spawnPoints = [];
	private Color[] _spawnPointBaseColors = [];
	private bool _spawnPointsDimmed;
	private bool _ending;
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
		_sceneTree = GetTree();
		_sceneTree.Paused = false;
		_ending = false;
		GlData.ResetSession();
		年 = 0;
		月 = 1;
		GlData.Instance.Log += OnSingletonsOnLog;
		GlData.Instance.Announcement += OnAnnouncement;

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
		_timerNode.ProcessMode = ProcessModeEnum.Pausable;
		_gameplayRoot = GetNode<StaticBody2D>("StaticBody2D");
		_gameplayRoot.ProcessMode = ProcessModeEnum.Pausable;
		_introRect = GetNode<ColorRect>("CanvasLayer2/ColorRect");
		_introLabel = _introRect.GetNode<Label>("Label");
		_finishLabel = GetNode<Label>("CanvasLayer2/Label");
		_opportunityPoint = GetNode<RigidBody2D>("%机缘点");
		_spawnPoints = [红出生点, 黄出生点, 蓝出生点, 绿出生点, _opportunityPoint];
		_spawnPointBaseColors = [
			红出生点.Modulate,
			黄出生点.Modulate,
			蓝出生点.Modulate,
			绿出生点.Modulate,
			_opportunityPoint.Modulate
		];
		_spawnAnims = [
			红出生点.GetNode<AnimationPlayer>("AnimationPlayer"),
			黄出生点.GetNode<AnimationPlayer>("AnimationPlayer"),
			蓝出生点.GetNode<AnimationPlayer>("AnimationPlayer"),
			绿出生点.GetNode<AnimationPlayer>("AnimationPlayer")
		];

		ApplyVisualStyle();
		VisualFx.Init(this);
		_announcementMarkers = new AnnouncementMarkerLayer {
			Name = "AnnouncementMarkers",
			ZIndex = 12
		};
		AddChild(_announcementMarkers);
		SetupFocusCamera();
		公告.Modulate = new Color(1f, 1f, 1f, 0f);

		_introLabel.Text = $"限时 {限时} 年，修为最高者所在的阵营获胜";
		var tween = CreateTween();
		tween.TweenInterval(2);
		tween.TweenProperty(_introLabel, ModulateAPath, 0, 0.5);
		tween.TweenCallback(Callable.From(StartGame));
	}

	public override void _ExitTree() {
		ReleaseSpecialTimePause();
		VisualFx.Shutdown();
		_announcementMarkers?.Clear();
		GlData.Instance?.Log -= OnSingletonsOnLog;
		GlData.Instance?.Announcement -= OnAnnouncement;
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
		if (!_specialTimePaused) {
			Ball.TickTips(delta);
			VisualFx.Tick(delta);
		}
		UpdateAnnouncement(delta);
		UpdateBallFocus();
		UpdateFocusCamera(delta);
	}

	private void ReleaseSpecialTimePause() {
		if (!_specialTimePaused) {
			SpecialTimePauseActive = false;
			return;
		}
		_specialTimePaused = false;
		SpecialTimePauseActive = false;
		if (_sceneTree is not null) {
			_sceneTree.Paused = _treePausedBeforeSpecial;
		}
		ProcessMode = ProcessModeEnum.Inherit;
	}

	private void SetSpecialTimePause(bool pause) {
		if (_specialTimePaused == pause) return;
		if (pause) {
			_treePausedBeforeSpecial = _sceneTree is not null && _sceneTree.Paused;
			_specialTimePaused = true;
			SpecialTimePauseActive = true;
			ProcessMode = ProcessModeEnum.Always;
			if (_sceneTree is not null) {
				_sceneTree.Paused = true;
			}
		} else {
			ReleaseSpecialTimePause();
		}
	}

	private void SetupFocusCamera() {
		// Camera2D 已在 scenes/main.tscn 中定义（process_callback = Physics），
		// 避免开启物理插值时在代码中动态添加默认 Idle 回调的 Camera2D 产生引擎警告。
		_focusCamera = GetNode<Camera2D>("FocusCamera");
		_focusCamera.MakeCurrent();
		_focusAtGoal = true;
		_focusWasActive = false;
	}

	private void UpdateBallFocus() {
		var balls = GlData.活跃武者;
		bool hasAnnouncement = _currentAnnouncement is not null && _currentAnnouncement.Subjects.Count > 0;
		var subjects = hasAnnouncement ? _currentAnnouncement.Subjects : null;
		for (int i = 0; i < balls.Count; i++) {
			var ball = balls[i];
			bool isTarget = false;
			if (hasAnnouncement) {
				ulong instanceId = ball.GetInstanceId();
				int generation = ball.Generation;
				for (int j = 0; j < subjects.Count; j++) {
					var subject = subjects[j];
					if (!subject.IsBuilding && subject.InstanceId == instanceId && subject.Generation == generation) {
						isTarget = true;
						break;
					}
				}
			}
			ball.SetAnnouncementDim(hasAnnouncement && !isTarget);
		}

		// 传承/禁地与出生地也参与公告压暗；公告指向的禁地本身保持高亮。
		var children = 地图.GetChildren();
		for (int i = 0; i < children.Count; i++) {
			if (children[i] is not 传承 item) continue;
			bool isTarget = false;
			if (hasAnnouncement) {
				ulong instanceId = item.GetInstanceId();
				for (int j = 0; j < subjects.Count; j++) {
					var subject = subjects[j];
					if (subject.IsBuilding && subject.InstanceId == instanceId) {
						isTarget = true;
						break;
					}
				}
			}
			item.SetAnnouncementDim(hasAnnouncement && !isTarget);
		}
		SetSpawnPointsDim(hasAnnouncement);
	}

	private void SetSpawnPointsDim(bool dim) {
		if (_spawnPointsDimmed == dim) return;
		_spawnPointsDimmed = dim;
		for (int i = 0; i < _spawnPoints.Length; i++) {
			var point = _spawnPoints[i];
			var current = point.Modulate;
			var baseColor = _spawnPointBaseColors[i];
			point.Modulate = dim
				? new Color(baseColor.R * 0.62f, baseColor.G * 0.64f, baseColor.B * 0.70f, current.A)
				: new Color(baseColor.R, baseColor.G, baseColor.B, current.A);
		}
	}

	private static bool IsSpecialAnnouncement(AnnouncementData data) {
		if (data is null) return false;
		// 每次“率先突破到某境界”都是该境界的首个突破公告，全部按特殊公告聚焦并暂停时间。
		if (data.Kind == AnnouncementKind.Breakthrough) return true;
		if (data.Kind == AnnouncementKind.RuinAvatar) return true;
		if (data.Kind == AnnouncementKind.TabooDeath) return true;
		if (data.Kind == AnnouncementKind.FounderDeath) return true;
		if (data.Kind == AnnouncementKind.Death) {
			for (int i = 0; i < data.Subjects.Count; i++) {
				if (data.Subjects[i].RealmName == SpecialRealmName) return true;
			}
		}
		return false;
	}

	private void UpdateFocusCamera(double delta) {
		if (_focusCamera is null) return;
		bool active = _currentAnnouncement is not null
			&& _announcementPhase != AnnouncementPhase.Idle
			&& _announcementPhase != AnnouncementPhase.FadeOut
			&& IsSpecialAnnouncement(_currentAnnouncement);
		Vector2 goalPosition = ArenaCenter;
		float goalZoom = 1f;
		if (active) {
			var subjects = _currentAnnouncement.Subjects;
			if (subjects.Count > 0) {
				AnnouncementRegistry.Resolve(subjects[0], out Node2D liveNode, out Vector2 position, out bool _);
				Vector2 focus = liveNode is not null ? liveNode.GlobalPosition : position;
				goalZoom = FocusZoom;
				Vector2 half = new Vector2(ArenaSize.X * 0.5f / goalZoom, ArenaSize.Y * 0.5f / goalZoom);
				goalPosition = new Vector2(
					Mathf.Clamp(focus.X, half.X, ArenaSize.X - half.X),
					Mathf.Clamp(focus.Y, half.Y, ArenaSize.Y - half.Y));
			} else {
				active = false;
			}
		}
		SetSpecialTimePause(active);
		if (active != _focusWasActive) {
			_focusWasActive = active;
			_focusAtGoal = false;
		}
		if (!active && _focusAtGoal) return;
		float speed = active ? 7.5f : 5.5f;
		float t = 1f - Mathf.Exp(-speed * (float)delta);
		Vector2 camPos = _focusCamera.Position;
		float camZoom = _focusCamera.Zoom.X;
		Vector2 nextPos = camPos.Lerp(goalPosition, t);
		float nextZoom = Mathf.Lerp(camZoom, goalZoom, t);
		Vector2 halfNow = new Vector2(ArenaSize.X * 0.5f / nextZoom, ArenaSize.Y * 0.5f / nextZoom);
		nextPos = new Vector2(
			Mathf.Clamp(nextPos.X, halfNow.X, ArenaSize.X - halfNow.X),
			Mathf.Clamp(nextPos.Y, halfNow.Y, ArenaSize.Y - halfNow.Y));
		if (nextPos.DistanceSquaredTo(goalPosition) < 0.01f && Mathf.Abs(nextZoom - goalZoom) < 0.0005f) {
			nextPos = goalPosition;
			nextZoom = goalZoom;
			_focusAtGoal = true;
		}
		if (nextPos.DistanceSquaredTo(camPos) > 0.0001f) {
			_focusCamera.Position = nextPos;
		}
		if (Mathf.Abs(nextZoom - camZoom) > 0.00001f) {
			_focusCamera.Zoom = Vector2.One * nextZoom;
		}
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
		if (_specialTimePaused) return;
		if (_logCooldown > 0) _logCooldown -= delta;
		if (_logs.Count > 0 && _logCooldown <= 0) {
			日志.AppendText(_logs.Dequeue());
			日志.AppendText("[font_size=6]\n\n[/font_size]");
			_logCooldown = LogInterval;
		}

	}

	private void OnAnnouncement(AnnouncementData data) {
		if (data is null || _ending) return;
		// 清理已经失效的对象快照，避免伪造/陈旧的 InstanceId 进入公告标记解析。
		for (int i = data.Subjects.Count - 1; i >= 0; i--) {
			var subject = data.Subjects[i];
			if (subject is null || !AnnouncementRegistry.IsPlausibleInstanceId(subject.InstanceId)) {
				data.Subjects.RemoveAt(i);
			}
		}
		data.Stamp(年, 月);
		if (data.HasPrimaryKey) {
			if (_currentAnnouncement is not null && _currentAnnouncement.PrimaryKey == data.PrimaryKey) {
				_currentAnnouncement.MergeFrom(data);
				公告.Text = _currentAnnouncement.RenderText();
				_announcementMarkers?.Show(_currentAnnouncement.Subjects);
				_announcementPhase = AnnouncementPhase.Hold;
				_announcementPhaseTime = 0;
				SetAnnouncementAlpha(1f);
				return;
			}
			for (int i = 0; i < _announcementQueue.Count; i++) {
				if (_announcementQueue[i].PrimaryKey == data.PrimaryKey) {
					_announcementQueue[i].MergeFrom(data);
					return;
				}
			}
		}
		_announcementQueue.Add(data);
	}

	private void UpdateAnnouncement(double delta) {
		if (_currentAnnouncement is null) {
			if (_announcementQueue.Count == 0) return;
			_currentAnnouncement = _announcementQueue[0];
			_announcementQueue.RemoveAt(0);
			公告.Text = _currentAnnouncement.RenderText();
			_announcementPhase = AnnouncementPhase.FadeIn;
			_announcementPhaseTime = 0;
			SetAnnouncementAlpha(0f);
			_announcementMarkers?.Show(_currentAnnouncement.Subjects);
		}

		_announcementPhaseTime += delta;
		switch (_announcementPhase) {
			case AnnouncementPhase.FadeIn: {
				float t = Mathf.Clamp((float)(_announcementPhaseTime / AnnouncementFadeIn), 0f, 1f);
				SetAnnouncementAlpha(Mathf.Sin(t * Mathf.Pi * 0.5f));
				if (t >= 1f) {
					SetAnnouncementAlpha(1f);
					_announcementPhase = AnnouncementPhase.Hold;
					_announcementPhaseTime = 0;
				}
				break;
			}
			case AnnouncementPhase.Hold: {
				double hold = _announcementQueue.Count >= 6 ? AnnouncementHoldVeryDense
					: _announcementQueue.Count >= 3 ? AnnouncementHoldDense
					: _announcementQueue.Count >= 1 ? AnnouncementHoldShort
					: AnnouncementHoldBase;
				if (_announcementPhaseTime >= hold) {
					_announcementPhase = AnnouncementPhase.FadeOut;
					_announcementPhaseTime = 0;
				}
				break;
			}
			case AnnouncementPhase.FadeOut: {
				float t = Mathf.Clamp((float)(_announcementPhaseTime / AnnouncementFadeOut), 0f, 1f);
				float eased = 1f - t * t * (3f - 2f * t);
				SetAnnouncementAlpha(eased);
				if (t >= 1f) {
					SetAnnouncementAlpha(0f);
					_announcementMarkers?.Clear();
					_currentAnnouncement = null;
					_announcementPhase = AnnouncementPhase.Idle;
					_announcementPhaseTime = 0;
				}
				break;
			}
		}
	}

	private void SetAnnouncementAlpha(float alpha) {
		if (公告 is null) return;
		var color = 公告.Modulate;
		color.A = alpha;
		公告.Modulate = color;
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
			GlData.当前年 = 年;
			for (int i = 0; i < balls.Count; ) {
				var ball = balls[i];
				ball.过年();
				if (i < balls.Count && ReferenceEquals(balls[i], ball)) i++;
			}

			if (年 > 限时) {
				StartEndSequence();
				return;
			}

			if (年 % 5 == 0) {
				SpawnFour();
			}
		}

		境界榜.更新();
		杀戮榜.更新();
		资质榜.更新();
		RefreshSpecialBadges();

		年月.Text = $"{年}年{月}月";
		if (_yearProgressFill is not null) {
			float progress = Mathf.Clamp(月 / 12f, 0f, 1f);
			_yearProgressFill.Size = new Vector2(YearProgressWidth * progress, 2f);
		}
	}

	private void RefreshSpecialBadges() {
		var realmTop = 境界榜.榜首;
		var killTop = 杀戮榜.榜首;
		var aptitudeTop = 资质榜.榜首;
		var balls = GlData.活跃武者;
		for (int i = 0; i < balls.Count; i++) {
			var ball = balls[i];
			int mask = 0;
			if (ReferenceEquals(ball, realmTop)) mask |= BallBadge.RealmLeaderBit;
			if (ReferenceEquals(ball, killTop)) mask |= BallBadge.KillLeaderBit;
			if (ReferenceEquals(ball, aptitudeTop)) mask |= BallBadge.AptitudeLeaderBit;
			ball.SetLeaderBadges(mask);
		}
	}

	private async void StartEndSequence() {
		if (_ending) return;
		_ending = true;
		_timerNode.Stop();
		_announcementQueue.Clear();
		_currentAnnouncement = null;
		_announcementPhase = AnnouncementPhase.Idle;
		_announcementPhaseTime = 0;
		SetAnnouncementAlpha(0f);
		_announcementMarkers?.Clear();
		ReleaseSpecialTimePause();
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
		// 禁忌之球是独立事件，不参与四色常规名次；但若场上只剩禁忌之球，则由禁忌独存收场（避免结算界面空白卡死）。
		Ball one = null;
		for (int i = 0; i < sorted.Length; i++) {
			if (!sorted[i].禁忌) {
				one = sorted[i];
				break;
			}
		}
		if (one is null) {
			for (int i = 0; i < sorted.Length; i++) {
				if (sorted[i] is { 禁忌: true } && !sorted[i].已死) {
					one = sorted[i];
					break;
				}
			}
		}
		if (one is null) return null;
		for (int i = 0; i < sorted.Length; i++) {
			var ball = sorted[i];
			if (ball == one) {
				ball.Sleeping = true;
				ball.Freeze = true;
			} else if (ball.禁忌) {
				ball.Sleeping = true;
				ball.Freeze = true;
			} else if (one.禁忌 || ball.身份 != one.身份) {
				ball.死();
			} else {
				ball.Sleeping = true;
				ball.Freeze = true;
			}
		}
		return one;
	}

	private static int CompareFinalBalls(Ball a, Ball b) {
		// 禁忌之球不参与常规名次比较（气血/战力用固定排序值），仅用于 PrepareEnd 挑选四色胜者。
		if (a.禁忌 || b.禁忌) {
			if (a.禁忌 && b.禁忌) return 0;
			return a.禁忌 ? 1 : -1;
		}
		int realm = ((int)b.境界).CompareTo((int)a.境界);
		if (realm != 0) return realm;
		double ratioA = a.修为上限 > 0 ? a.修为 / a.修为上限 : 0.0;
		double ratioB = b.修为上限 > 0 ? b.修为 / b.修为上限 : 0.0;
		return ratioB.CompareTo(ratioA);
	}

	private void 结束(Ball ball) {
		_introRect.Visible = true;
		_finishLabel.AddThemeColorOverride(FontColorProp, ball.BodyColor);
		if (ball.禁忌) {
			// 禁忌之球没有寿命与修为，结算文本不显示这两项。
			_finishLabel.Text = $"时辰到，四色俱灭，禁忌独存！\n名字：{ball.名字}\n境界：{ball.RealmName}\n生命：{ball.生命}/{ball.生命上限}\n资质：{ball.资质:F1}\n伤害：{ball.伤害:F1}\n杀敌：{ball.击杀数}";
			return;
		}
		_finishLabel.Text = $"时辰到，{ball.身份}色胜利！\n名字：{ball.名字}\n境界：{ball.RealmName}\n寿命：{ball.年龄}/{ball.寿命}\n生命：{ball.生命}/{ball.生命上限}\n修为：{ball.修为:F1}/{ball.修为上限}\n资质：{ball.资质:F1}\n伤害：{ball.伤害:F1}\n杀敌：{ball.击杀数}";
	}

	/// <summary>在指定位置生成由禁地圆满化形而来的灰色禁忌之球（归入「无」阵营，无寿命/修为，境界显示「禁忌」）。</summary>
	public static Ball SpawnTaboo(Vector2 pos, 设定.属性值 inherit) {
		// 先配置禁忌态，再入树/播出生特效，确保首帧即为灰色禁忌球而非「无」阵营普通球。
		Ball ball = GlData.Ball.Instantiate<Ball>();
		string newName = GlData.GetGenerateRandomChineseCharacter();
		ball.GlobalPosition = pos;
		ball.LinearVelocity = RandomSpawnVelocity();
		ball.名字 = newName;
		ball.身份 = 设定.禁忌阵营;
		ball.境界 = 设定.境界.武徒;
		ball.年龄 = 0;
		ball.AddToGroup(设定.禁忌阵营);
		ball.ConfigureTaboo(inherit);
		ball.Ready += ball.出生;
		ball.Ready += ball.ApplyTabooAfterReady;
		return ball;
	}

	private static Vector2 RandomSpawnVelocity() {
		return new Vector2((float)GD.RandRange(-10.0, 10.0), (float)GD.RandRange(-10.0, 10.0)).Normalized() * 45;
	}

	public static Ball 出生(string 身份, Vector2 pos) {
		Ball ball = GlData.Ball.Instantiate<Ball>();
		string newName = GlData.GetGenerateRandomChineseCharacter();
		ball.GlobalPosition = pos;
		ball.LinearVelocity = RandomSpawnVelocity();
		ball.名字 = newName;
		ball.身份 = 身份;
		ball.境界 = 设定.境界.武徒;
		ball.年龄 = 0;
		ball.AddToGroup(身份);
		ball.Ready += ball.出生;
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
		string[] guideLines = ["圆环 · 修为   标签 · 年龄与生命", "金印·开道者  金冠/双剑/玉璧·榜首", "同道相逢，强者夺其修为", "同境切磋，异境指导，受教者每年一次", "寿尽身死，可留传承", "每逢五载，新武者出世", "禁地圆满化形，禁忌降世与万色为敌"];
		for (int i = 0; i < guideLines.Length; i++) {
			hud.AddChild(MakeLabel(guideLines[i], new Vector2(46, 584 + i * 32), new Vector2(330, 28), 17, new Color(0.76f, 0.79f, 0.85f, 0.9f)));
		}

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

	private void OnSingletonsOnLog(string text, bool announcement = false) {
		_logs.Enqueue(text);
	}
}
