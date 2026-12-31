using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Godot;
using Timer = Godot.Timer;

namespace 球武道.scripts;

public partial class Main : Node2D {
	private static readonly NodePath ModulateAPath = "modulate:a";
	private static readonly StringName BlinkName = "闪烁";
	private const double LogInterval = 0.05;
	private static readonly Regex LogFontSizeTagRegex = new(@"\[/?font_size(?:=\d+)?\]", RegexOptions.Compiled);

	private readonly Queue<string> _logs = new(64);
	private bool _logHasEntry;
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
	private 决斗场 _duelField;
	private ColorRect _transitionDim;
	private Label _transitionTitle;
	private Label _transitionSubtitle;
	private int _opportunityGiftYear = -1;
	public 决斗场 DuelField => _duelField;
	public bool Ending => _ending;
	public int OpportunityGiftYear => _opportunityGiftYear;
	private RigidBody2D _opportunityPoint;
	private RigidBody2D[] _spawnPoints = [];
	private Color[] _spawnPointBaseColors = [];
	private bool _spawnPointsDimmed;
	private bool _ending;
	private AnimationPlayer[] _spawnAnims = [];
	private AnimationPlayer _opportunityAnim;
	private OpportunityZone _opportunityZone;
	private Label _zoneStatusLabel;
	private ColorRect _yearProgressFill;
	private Label _fpsLabel;
	private float _fpsRefreshTimer;
	private float _fpsDisplay;
	private const float YearProgressWidth = 318f;
	private const float IntroSeconds = 4.5f;
	private const float IntroFadeSeconds = 0.5f;
	private const float DuelFadeInSeconds = 0.65f;
	private const float DuelWorldFadeOutSeconds = 0.65f;
	private const float DuelShowcaseDimAlpha = 0.30f;
	private const float DuelTitleHoldSeconds = 2.2f;
	private const float DuelTitleFadeOutSeconds = 0.45f;
	private const float DuelDimFadeOutSeconds = 0.55f;
	private const double OpportunityGiftAptitudePercent = 0.05;
	private const double OpportunityGiftLifePercent = 0.02;
	private static readonly string[] GuideLines = [
		"圆环 · 修为   标签 · 年龄与生命",
		"金印·开道者  金冠/双剑/玉璧·榜首",
		"同道相逢，强者夺其修为",
		"同境切磋，异境指导，受教者每年一次",
		"寿尽身死，可留传承",
		"每逢五载，新武者出世",
		"禁地覆灭，机缘发球区投球定机缘",
		"禁地圆满化形，禁忌降世与万色为敌",
		"年满开启决斗场：每色取境界、攻击、当前生命最高三人，禁忌尽数入场",
		"决斗场内禁切磋指导，场地逐步收缩，最后存活的阵营获胜"
	];
	private static readonly string[] FourFactions = ["红", "黄", "蓝", "绿"];

	public static Main Instance { get; private set; }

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

	public override void _EnterTree() {
		Instance = this;
	}

	public override void _Ready() {
		_sceneTree = GetTree();
		_sceneTree.Paused = false;
		_ending = false;
		_opportunityGiftYear = -1;
		GlData.ResetSession();
		年 = 0;
		月 = 1;
		GlData.Instance.Log += OnSingletonsOnLog;
		GlData.Instance.Announcement += OnAnnouncement;
		GlData.RuinCollapsed += OnRuinCollapsed;
		GlData.TabooDied += OnTabooDied;

		年月 = GetNode<Label>("%年月");
		日志 = GetNode<RichTextLabel>("%日志");
		日志.Clear();
		_logHasEntry = false;
		公告 = GetNode<RichTextLabel>("%公告");
		境界榜 = GetNode<境界榜>("%境界榜");
		杀戮榜 = GetNode<杀戮榜>("%杀戮榜");
		资质榜 = GetNode<资质榜>("%资质榜");
		地图 = GetNode<CanvasGroup>("%地图");
		红出生点 = GetNode<RigidBody2D>("%红出生点");
		黄出生点 = GetNode<RigidBody2D>("%黄出生点");
		蓝出生点 = GetNode<RigidBody2D>("%蓝出生点");
		绿出生点 = GetNode<RigidBody2D>("%绿出生点");

		//出生点阵营色已写入 scenes/main.tscn 各出生点实例的 modulate。
		_timerNode = GetNode<Timer>("Timer");
		_gameplayRoot = GetNode<StaticBody2D>("StaticBody2D");
		_introRect = GetNode<ColorRect>("CanvasLayer2/ColorRect");
		_introLabel = _introRect.GetNode<Label>("Label");
		_opportunityPoint = GetNode<RigidBody2D>("%机缘点");
		_opportunityPoint.BodyEntered += OnOpportunityPointBodyEntered;
		_transitionDim = GetNodeOrNull<ColorRect>("%TransitionDim");
		_transitionTitle = GetNodeOrNull<Label>("%TransitionTitle");
		_transitionSubtitle = GetNodeOrNull<Label>("%TransitionSubtitle");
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
		_opportunityAnim = _opportunityPoint.GetNodeOrNull<AnimationPlayer>("AnimationPlayer");

		ApplyVisualStyle();
		VisualFx.Init(this);
		_announcementMarkers = new AnnouncementMarkerLayer {
			Name = "AnnouncementMarkers",
			ZIndex = 12
		};
		AddChild(_announcementMarkers);
		SetupFocusCamera();

		ConfigureIntroLabel();
		var tween = CreateTween();
		tween.TweenInterval(IntroSeconds);
		tween.TweenProperty(_introLabel, ModulateAPath, 0, IntroFadeSeconds);
		tween.TweenCallback(Callable.From(StartGame));
	}

	public override void _ExitTree() {
		ReleaseSpecialTimePause();
		VisualFx.Shutdown();
		_announcementMarkers?.Clear();
		GlData.Instance?.Log -= OnSingletonsOnLog;
		GlData.Instance?.Announcement -= OnAnnouncement;
		GlData.RuinCollapsed -= OnRuinCollapsed;
		GlData.TabooDied -= OnTabooDied;
		if (_duelField is not null && GodotObject.IsInstanceValid(_duelField)) {
			_duelField.ArenaEntered -= OnDuelArenaEntered;
			_duelField.ShowcaseFinished -= OnDuelShowcaseFinished;
		}
		if (_opportunityPoint is not null && GodotObject.IsInstanceValid(_opportunityPoint)) {
			_opportunityPoint.BodyEntered -= OnOpportunityPointBodyEntered;
		}
		if (ReferenceEquals(Instance, this)) Instance = null;
	}

	/// <summary>开始说明阶段：显示限时规则与完整观战指南（原左侧观战指南文本移至此处）。</summary>
	private void ConfigureIntroLabel() {
		// 字号/描边/行距/对齐/遮罩样式已写入 scenes/main.tscn 的 CanvasLayer2；
		// 这里只运行时拼接含导出参数「限时」的规则文本。
		var sb = new System.Text.StringBuilder(256);
		sb.Append($"限时 {限时} 年\n年满后诸强入决斗场，最后存活的阵营获胜");
		for (int i = 0; i < GuideLines.Length; i++) {
			sb.Append('\n').Append(GuideLines[i]);
		}
		_introLabel.Text = sb.ToString();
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
		_opportunityAnim?.Play(BlinkName);

		_timerNode.Start();
		SpawnFour();
	}

	public override void _Process(double delta) {
		if (!_specialTimePaused) {
			Ball.TickTips(delta);
			VisualFx.Tick(delta);
		}
		UpdateFps(delta);
		if (_duelField is not null) return;
		UpdateAnnouncement(delta);
		UpdateBallFocus();
		UpdateFocusCamera(delta);
	}

	/// <summary>FPS 显示：每 0.25 秒取引擎实时帧率刷新右下角标签（暂停/特殊聚焦期间也持续刷新）。</summary>
	private void UpdateFps(double delta) {
		if (_fpsLabel is null) return;
		_fpsRefreshTimer -= (float)delta;
		if (_fpsRefreshTimer > 0.0) return;
		_fpsRefreshTimer = 0.25f;
		double fpsRaw = Engine.GetFramesPerSecond();
		float fps = (float)fpsRaw;
		if (!float.IsFinite(fps) || fps <= 0f) fps = _fpsDisplay > 0f ? _fpsDisplay : 1f;
		_fpsDisplay = fps;
		_fpsLabel.Text = $"FPS {(int)Mathf.Round(fps)}";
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

		// 传承/禁地与出生地也参与公告压暗；公告指向的传承/禁地本身保持高亮。
		var children = 地图.GetChildren();
		for (int i = 0; i < children.Count; i++) {
			Node child = children[i];
			if (child is not (传承 or 禁地)) {
				// 机缘资源同样参与公告压暗（机缘不是公告目标，公告期间统一变暗）。
				if (child is 机缘 opp) opp.SetAnnouncementDim(hasAnnouncement);
				continue;
			}
			bool isTarget = false;
			if (hasAnnouncement) {
				ulong instanceId = child.GetInstanceId();
				for (int j = 0; j < subjects.Count; j++) {
					var subject = subjects[j];
					if (subject.IsBuilding && subject.InstanceId == instanceId) {
						isTarget = true;
						break;
					}
				}
			}
			bool dim = hasAnnouncement && !isTarget;
			if (child is 传承 inheritance) inheritance.SetAnnouncementDim(dim);
			else if (child is 禁地 ruin) ruin.SetAnnouncementDim(dim);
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
		if (_ending) return;
		// 特殊时间暂停期间仍继续吐出日志，避免暂停/聚焦结束后一次性补刷大段积压记录。
		if (_logCooldown > 0) _logCooldown -= delta;
		if (_logs.Count > 0 && _logCooldown <= 0) {
			AppendLogEntry(_logs.Dequeue());
			_logCooldown = LogInterval;
		}
	}

	/// <summary>
	/// 增量追加一条江湖纪事日志：不再维护历史队列/重写整段文本（整段裁剪会触发 RichTextLabel 全量重排版，开销远大于追加）。
	/// 条目之间用单个换行符分隔，段间距由 RichTextLabel 节点自身的 paragraph_separation 控制。
	/// </summary>
	private void AppendLogEntry(string entry) {
		if (日志 is null || string.IsNullOrEmpty(entry)) return;
		if (_logHasEntry) 日志.AppendText("\n");
		_logHasEntry = true;
		日志.AppendText(entry);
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

	/// <summary>
	/// 年满终局转场：停止计时、公告、机缘发球区与出生点演出并冻结大世界；隐藏大世界 HUD 后，
	/// 决斗场标题开始显示的同时，参选小球从中央大战场原位飞出到亮名展示位（大世界与未参战球仍作为背景可见），
	/// 展示结束后进入入阵阶段：移除大世界、显出决斗场边框与标题，众球飞入席位并正式开战。
	/// </summary>
	private void StartEndSequence() {
		if (_ending) return;
		_ending = true;
		_timerNode.Stop();
		_logs.Clear();
		_logCooldown = 0;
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
		_opportunityAnim?.Stop();
		_opportunityZone?.ResetZone();
		_opportunityZone?.SetProcess(false);

		// 冻结大世界：参战球、出生点与机缘点全部静止，地图内动画暂停（计时与发球区已在上面停止）。
		FreezeWorldForTransition();
		// 标题淡入至展示卡片期间，大地图用渐变动画淡出，避免未参战球/墙体等干扰亮名展示。
		FadeOutWorldForTransition();

		if (_focusCamera is not null) {
			_focusCamera.Position = ArenaCenter;
			_focusCamera.Zoom = Vector2.One;
			_focusAtGoal = true;
			_focusWasActive = false;
		}

		// 标题开始显示时只隐藏大世界 HUD（保留 FPS 层）；中央大战场留作选人飞出展示的背景。
		if (GetNodeOrNull<CanvasLayer>("HudLayer") is CanvasLayer hudLayer) hudLayer.Visible = false;
		if (GetNodeOrNull<CanvasLayer>("CanvasLayer2") is CanvasLayer canvasLayer2) canvasLayer2.Visible = false;

		var duelScene = GD.Load<PackedScene>("res://scenes/决斗场.tscn");
		if (duelScene is null) return;
		_duelField = duelScene.Instantiate<决斗场>();
		if (_duelField is null) return;
		AddChild(_duelField);
		_duelField.ArenaEntered += OnDuelArenaEntered;
		_duelField.ShowcaseFinished += OnDuelShowcaseFinished;
		// 选人并把参战球按大世界原位搬入决斗场待飞；大世界与未参战球暂留为背景，入阵时再移除。
		_duelField.Start(地图, _gameplayRoot, deferBattle: true);

		// 标题淡入与参战球从中央大战场飞出（BeginEntry -> ShowcaseReveal）同时开始。
		StartTransitionTitle();
		if (_duelField is not null && GodotObject.IsInstanceValid(_duelField)) {
			_duelField.BeginEntry();
		}
	}

	private void StartTransitionTitle() {
		if (_transitionDim is not null) {
			_transitionDim.Visible = true;
			_transitionDim.Modulate = new Color(1f, 1f, 1f, 0f);
			if (_transitionTitle is not null) {
				_transitionTitle.Visible = true;
				_transitionTitle.Modulate = new Color(1f, 1f, 1f, 0f);
			}
			if (_transitionSubtitle is not null) {
				_transitionSubtitle.Visible = true;
				_transitionSubtitle.Modulate = new Color(1f, 1f, 1f, 0f);
			}
			var tweenIn = CreateTween();
			tweenIn.SetParallel(true);
			tweenIn.SetTrans(Tween.TransitionType.Sine);
			tweenIn.SetEase(Tween.EaseType.InOut);
			tweenIn.TweenProperty(_transitionDim, "modulate:a", DuelShowcaseDimAlpha, DuelFadeInSeconds);
			if (_transitionTitle is not null) tweenIn.TweenProperty(_transitionTitle, "modulate:a", 1.0, DuelFadeInSeconds);
			if (_transitionSubtitle is not null) tweenIn.TweenProperty(_transitionSubtitle, "modulate:a", 1.0, DuelFadeInSeconds);
		}
		if (_transitionTitle is not null || _transitionSubtitle is not null) {
			FadeOutTransitionTitleAfterHold();
		}
	}

	/// <summary>亮名展示期间标题停留片刻后淡出，为进入决斗场顶部小标题让位。</summary>
	private async void FadeOutTransitionTitleAfterHold() {
		await ToSignal(GetTree().CreateTimer(DuelFadeInSeconds + DuelTitleHoldSeconds), "timeout");
		if (!GodotObject.IsInstanceValid(this) || !IsInsideTree()) return;
		if (_duelField is null || !GodotObject.IsInstanceValid(_duelField) || _duelField.ArenaVisible) {
			HideTransitionTitle();
			return;
		}
		var tweenOut = CreateTween();
		tweenOut.SetParallel(true);
		tweenOut.SetTrans(Tween.TransitionType.Sine);
		tweenOut.SetEase(Tween.EaseType.InOut);
		if (_transitionTitle is not null && GodotObject.IsInstanceValid(_transitionTitle)) {
			tweenOut.TweenProperty(_transitionTitle, "modulate:a", 0.0, DuelTitleFadeOutSeconds);
		}
		if (_transitionSubtitle is not null && GodotObject.IsInstanceValid(_transitionSubtitle)) {
			tweenOut.TweenProperty(_transitionSubtitle, "modulate:a", 0.0, DuelTitleFadeOutSeconds);
		}
		await ToSignal(tweenOut, "finished");
		if (!GodotObject.IsInstanceValid(this) || !IsInsideTree()) return;
		HideTransitionTitle();
	}

	private void HideTransitionTitle() {
		if (_transitionTitle is not null && GodotObject.IsInstanceValid(_transitionTitle)) _transitionTitle.Visible = false;
		if (_transitionSubtitle is not null && GodotObject.IsInstanceValid(_transitionSubtitle)) _transitionSubtitle.Visible = false;
	}

	/// <summary>亮名展示结束、即将飞入决斗场时恢复参战球榜首身份牌（榜单已冻结，保持与展示前一致）。</summary>
	private void OnDuelShowcaseFinished() {
		if (_duelField is null || !GodotObject.IsInstanceValid(_duelField)) return;
		var fighters = _duelField.Fighters;
		for (int i = 0; i < fighters.Count; i++) fighters[i].RestoreLeaderBadgesAfterShowcase();
	}

	/// <summary>决斗场进入入阵阶段（大世界卸下、场地边框与标题显露）：收尾标题，将转场暗幕淡出至零。</summary>
	private void OnDuelArenaEntered() {
		if (_duelField is not null && GodotObject.IsInstanceValid(_duelField)) {
			_duelField.ArenaEntered -= OnDuelArenaEntered;
			_duelField.ShowcaseFinished -= OnDuelShowcaseFinished;
		}
		HideTransitionTitle();
		if (_transitionDim is null || !GodotObject.IsInstanceValid(_transitionDim)) return;
		var fade = CreateTween();
		fade.TweenProperty(_transitionDim, "modulate:a", 0.0, DuelDimFadeOutSeconds);
		fade.TweenCallback(Callable.From(() => {
			if (_transitionDim is not null && GodotObject.IsInstanceValid(_transitionDim)) _transitionDim.Visible = false;
		}));
	}

	/// <summary>标题淡入、参战球飞出展示时让仍留在中央的大地图（未参战球、墙体、禁地、传承等）渐隐，不直接硬切。</summary>
	private void FadeOutWorldForTransition() {
		if (_gameplayRoot is null || !GodotObject.IsInstanceValid(_gameplayRoot)) return;
		_gameplayRoot.Modulate = Colors.White;
		_gameplayRoot.Visible = true;
		var fade = CreateTween();
		fade.SetTrans(Tween.TransitionType.Sine);
		fade.SetEase(Tween.EaseType.InOut);
		fade.TweenProperty(_gameplayRoot, "modulate:a", 0.0, DuelWorldFadeOutSeconds);
		fade.TweenCallback(Callable.From(() => {
			if (_gameplayRoot is not null && GodotObject.IsInstanceValid(_gameplayRoot)) _gameplayRoot.Visible = false;
		}));
	}

	/// <summary>年满转场开始时冻结大世界：停止球运动与地图动画，避免黑幕淡入期间世界继续变化。</summary>
	private void FreezeWorldForTransition() {
		var balls = GlData.活跃武者;
		for (int i = 0; i < balls.Count; i++) {
			var ball = balls[i];
			if (ball is null || !GodotObject.IsInstanceValid(ball) || ball.已死) continue;
			ball.Freeze = true;
			ball.Sleeping = true;
			ball.LinearVelocity = Vector2.Zero;
		}
		for (int i = 0; i < _spawnPoints.Length; i++) {
			var point = _spawnPoints[i];
			if (point is null || !GodotObject.IsInstanceValid(point)) continue;
			point.Freeze = true;
			point.Sleeping = true;
			point.LinearVelocity = Vector2.Zero;
		}
		if (地图 is not null && GodotObject.IsInstanceValid(地图)) {
			地图.ProcessMode = ProcessModeEnum.Disabled;
		}
	}

	/// <summary>
	/// 机缘出生点年度馈赠：普通（非禁忌）武者小球碰到机缘出生点时，首个触碰者获得资质 +5%（向上取整到 0.1，最少 0.1）
	/// 与回复 2% 生命；同一自然年内（按公历年月）仅第一名小球可获得，之后该年不再馈赠，次年重新开放。
	/// 禁忌之球无法触发或获得此馈赠。
	/// </summary>
	private void OnOpportunityPointBodyEntered(Node body) {
		if (_ending || body is not Ball ball) return;
		if (!GodotObject.IsInstanceValid(ball) || ball.已死 || !ball.IsInsideTree() || ball.禁忌) return;
		if (_opportunityGiftYear == 年) return;
		_opportunityGiftYear = 年;

		// 资质 +5%（按 0.1 取整，最少 0.1）。
		double aptitudeGain = Math.Max(Mathf.Snapped(ball.资质 * OpportunityGiftAptitudePercent, 0.1), 0.1);
		ball.应用属性(设定.属性名.资质, aptitudeGain);

		// 生命回复 2%（基于生命上限，最多回满）。
		int missing = Mathf.Max(ball.生命上限 - ball.生命, 0);
		int heal = Mathf.Max(Mathf.CeilToInt((float)(ball.生命上限 * OpportunityGiftLifePercent)), 1);
		int healed = Mathf.Min(heal, missing);
		if (healed > 0) ball.应用属性(设定.属性名.生命, healed);

		// 年度馈赠特效：以机缘出生点为中心的金色/武者阵营色双环 + 星芒 + 武者光晕脉冲，确保明显可见。
		VisualFx.Friendly(ball.GlobalPosition, ball.BodyColor, true);
		VisualFx.Pickup(ball.GlobalPosition, ball.BodyColor);
		ball.PlayGlowPulse();
		string lifeText = healed > 0 ? $"生命 +{healed}" : "生命已满";
		GlData.MainLog(
			$"[color={ball.BodyColor.ToHtml()}][font_size=21]{ball.名字}【{ball.RealmName}】[/font_size][/color]触及机缘出生点，获年度馈赠：资质 +{FormatAptitudeGift(aptitudeGain)}，{lifeText}（本年度机缘已馈赠）",
			false);
	}

	private static string FormatAptitudeGift(double value) {
		return value.ToString("F1");
	}

	/// <summary>在指定位置生成由禁地圆满化形而来的灰色禁忌之球（归入「无」阵营，无寿命/修为，境界显示「禁忌」）。</summary>
	public static Ball SpawnTaboo(Vector2 pos, 设定.属性值 inherit, string name = null) {
		// 先配置禁忌态，再入树/播出生特效，确保首帧即为灰色禁忌球而非「无」阵营普通球。
		Ball ball = GlData.Ball.Instantiate<Ball>();
		string newName = string.IsNullOrEmpty(name) ? GlData.GetGenerateRandomChineseCharacter() : name;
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

	/// <summary>禁地覆灭事件回调：机缘发球区投下一颗普通白色机缘球（延迟执行，避免在物理回调内改动节点树）。</summary>
	private void OnRuinCollapsed(GlData.RuinLegacySnapshot legacy) {
		Callable.From(() => QueueOpportunityBall(legacy, false)).CallDeferred();
	}

	/// <summary>禁忌之球陨落回调：机缘发球区投下一颗彩色百分比机缘球（方案2），其初始全属性由禁忌属性决定。</summary>
	private void OnTabooDied(GlData.TabooLegacySnapshot legacy) {
		Callable.From(() => QueueOpportunityBall(default, true, legacy)).CallDeferred();
	}

	private void QueueOpportunityBall(GlData.RuinLegacySnapshot legacy, bool isPercent, GlData.TabooLegacySnapshot tabooLegacy = default) {
		if (!GodotObject.IsInstanceValid(this) || !IsInsideTree() || _ending) return;
		if (isPercent) {
			_opportunityZone?.QueueTabooBall(tabooLegacy);
		} else {
			_opportunityZone?.QueueRuinBall(legacy);
		}
	}

	/// <summary>机缘出生点当前世界坐标（初始在地图中心，可被场上小球碰撞移动）。</summary>
	public static Vector2 GetOpportunityPointPosition() {
		var main = Instance;
		if (main is not null && GodotObject.IsInstanceValid(main) && main._opportunityPoint is not null && GodotObject.IsInstanceValid(main._opportunityPoint)) {
			return main._opportunityPoint.GlobalPosition;
		}
		return ArenaCenter;
	}

	/// <summary>供机缘发球区计算小球自带属性用的战场基准值（活跃四色球的均值与当前年份）。</summary>
	public static void GetOpportunityBaseline(out double avgCap, out double avgApt, out double avgAttack, out double currentYear) {
		avgCap = 0.0;
		avgApt = 0.0;
		avgAttack = 0.0;
		currentYear = 0.0;
		var main = Instance;
		if (main is not null && GodotObject.IsInstanceValid(main)) currentYear = main.年;
		var balls = GlData.活跃武者;
		int count = 0;
		for (int i = 0; i < balls.Count; i++) {
			var ball = balls[i];
			if (ball is null || ball.已死 || ball.禁忌) continue;
			avgCap += ball.修为上限;
			avgApt += ball.资质;
			avgAttack += ball.攻击;
			count++;
		}
		if (count > 0) {
			avgCap /= count;
			avgApt /= count;
			avgAttack /= count;
		} else {
			avgCap = 120.0;
			avgApt = 0.1;
			avgAttack = 1.0;
		}
	}

	/// <summary>由机缘发球区在出生格落格后调用：在机缘出生点当前位置生成一份机缘（普通白色机缘按累计绝对值，百分比机缘按百分比）。</summary>
	public static void SpawnOpportunityResource(Vector2 worldPos, double 灵机, double 慧根, double 续命, double 凝脉, double 攻击, bool isPercent = false) {
		var main = Instance;
		if (main is null || !GodotObject.IsInstanceValid(main) || !main.IsInsideTree() || main._ending) return;
		main.spawnOpportunityResource(worldPos, 灵机, 慧根, 续命, 凝脉, 攻击, isPercent);
	}

	private void spawnOpportunityResource(Vector2 worldPos, double 灵机, double 慧根, double 续命, double 凝脉, double 攻击, bool isPercent) {
		var node = GlData.Opportunity.Instantiate<机缘>();
		node.Setup(灵机, 慧根, 续命, 凝脉, 攻击, isPercent);
		node.GlobalPosition = worldPos;
		地图.AddChild(node);
		node.ResetPhysicsInterpolation();
		_opportunityZone?.RecordOpportunity();
		Color pickupColor = isPercent ? OpportunityZone.RainbowColor((float)(Time.GetTicksMsec() / 1000.0)) : Colors.White;
		VisualFx.Pickup(worldPos, pickupColor);
		var kinds = new List<string>(4);
		if (灵机 > 0.0) kinds.Add("灵机");
		if (慧根 > 0.0) kinds.Add("慧根");
		if (续命 > 0.0) kinds.Add("续命");
		if (凝脉 > 0.0) kinds.Add("凝脉");
		if (kinds.Count == 0) kinds.Add("机缘");
		string kindText = string.Join("·", kinds);
		if (isPercent) {
			string hex = pickupColor.ToHtml(false);
			GlData.MainLog($"[color=#{hex}][font_size=21]【百分比机缘·{kindText}】[/font_size][/color]降于机缘出生点，待有缘武者拾取（按自身属性百分比提升）", false);
		} else {
			GlData.MainLog($"[color=#ffffff][font_size=21]【机缘·{kindText}】[/font_size][/color]降于机缘出生点，待有缘武者拾取", false);
		}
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
		var hud = GetNode<Control>("HudLayer/Hud");
		_yearProgressFill = GetNodeOrNull<ColorRect>("%YearProgressFill");
		if (_yearProgressFill is not null) {
			_yearProgressFill.Size = new Vector2(YearProgressWidth * Mathf.Clamp(月 / 12f, 0f, 1f), 2f);
		}

		// HUD 静态元素（侧栏、标题、阵营行、发球区容器、印章、尘埃、背景材质等）已写入 scenes/main.tscn；
		// 此处仅保留动态文本/数值与需要按主题计算的少量运行时状态。
		if (hud.GetNodeOrNull<Label>("DateCaption") is Label dateCaption) {
			dateCaption.Text = $"限时 {限时} 年";
		}
		_zoneStatusLabel = hud.GetNodeOrNull<Label>("ZoneStatus");
		// FPS 标签位于独立 CanvasLayer（layer=4），不随大世界 HUD 隐藏，决斗场与结算期间仍可见。
		_fpsLabel = GetNodeOrNull<Label>("%FpsLabel");
		if (_fpsLabel is not null) {
			UpdateFps(1.0);
		}
		_opportunityZone = hud.GetNodeOrNull<OpportunityZone>("OpportunityZone");
		_opportunityZone?.BindLabels(_zoneStatusLabel);
	}

	private void OnSingletonsOnLog(string text, bool announcement = false) {
		if (_ending || string.IsNullOrEmpty(text)) return;
		// 统一日志字号：右侧江湖纪事全部采用节点自身字号（20 号），移除硬编码的 font_size 开闭标签，仅保留颜色等样式。
		// 同一条日志正文内部的换行改用 [br]（段落内硬换行，只吃 line_separation）；条目之间的分隔仍由 AppendLogEntry 的 \n（新段落）负责。
		string normalized = LogFontSizeTagRegex.Replace(text, "").Replace("\r\n", "\n").Replace("\n", "[br]");
		_logs.Enqueue($"{年}年{月}月：{normalized}");
	}
}
