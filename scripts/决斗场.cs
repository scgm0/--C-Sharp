using System;
using System.Collections.Generic;
using System.Text;
using Godot;

namespace 球武道.scripts;

/// <summary>
/// 决斗场：大世界年满后开启的终局战场。
/// 四色阵营各按「境界最高、攻击最高、当前生命最高」顺延选出至多三名武者（去重，每色最多 3 人，总计最多 12 人），
/// 所有存活禁忌之球一并入场；禁地、传承、机缘等地图物件与 HUD/年月计时全部停止。
/// 同阵营切磋与指导在决斗场中被禁用（仅保留物理弹开），场地分阶段向中心收缩以加快进程，
/// 最后存活的一个阵营（或唯一幸存的禁忌之球）获胜。
/// </summary>
public partial class 决斗场 : Node2D {
	private const float CenterX = 960f;
	private const float CenterY = 540f;
	private const float WallThickness = 30f;
	private const float BallRadius = 19.5f;
	private const float InitialBallSpeed = 290f;
	private const float TabooBallSpeed = 250f;
	private const float ShrinkDelay = 8f;
	private const float Stage1Width = 720f;
	private const float Stage1Height = 560f;
	private const float Stage2Width = 460f;
	private const float Stage2Height = 380f;
	private const float Stage1ShrinkSpeed = 32f;
	private const float Stage2ShrinkSpeed = 20f;
	private const float Stage2Wait = 5f;
	private const float ResultExitDelay = 6f;
	private const float FixedStep = 1f / 60f;
	private const float EntrySettleDelay = 0.38f;
	private const float EntryTrailInterval = 0.055f;
	private const float EntryOffscreenMargin = 140f;
	private const int FeedMaxLines = 4;

	[Export] public Rect2 InitialBounds { get; set; } = new(48f, 100f, 1824f, 780f);
	private static readonly string[] Factions = ["红", "黄", "蓝", "绿"];
	private static readonly Vector2[][] FactionSlots = [
		[new Vector2(430f, 260f), new Vector2(590f, 360f), new Vector2(300f, 380f)],
		[new Vector2(1490f, 260f), new Vector2(1330f, 360f), new Vector2(1620f, 380f)],
		[new Vector2(1490f, 820f), new Vector2(1330f, 720f), new Vector2(1620f, 700f)],
		[new Vector2(430f, 820f), new Vector2(590f, 720f), new Vector2(300f, 700f)]
	];
	private static readonly Color BorderGold = new(0.95f, 0.80f, 0.48f);
	private static readonly Color BorderHot = new(1.0f, 0.58f, 0.42f);

	private readonly List<Ball> _fighters = new(16);
	private readonly List<Vector2> _spawnVelocities = new(16);
	private readonly List<Vector2> _entryStarts = new(16);
	private readonly List<Vector2> _entryTargets = new(16);
	private readonly List<float> _entryDelays = new(16);
	private readonly List<float> _entryDurations = new(16);
	private readonly List<float> _entryTrailTimers = new(16);
	private readonly List<bool> _entryLaunched = new(16);
	private readonly List<bool> _entryLanded = new(16);
	private readonly List<string> _entryRoles = new(16);
	private readonly List<string> _feedLines = new(FeedMaxLines + 1);
	private readonly AnimatableBody2D[] _walls = new AnimatableBody2D[4];
	private readonly RectangleShape2D[] _wallRects = new RectangleShape2D[4];

	private bool _movie;
	private bool _started;
	private bool _entryActive;
	private float _entryElapsed;
	private float _entrySettle;
	private bool _battleActive;
	private bool _finished;
	private float _simTime;
	private float _finishElapsed;
	private int _stage; // 0=收缩前等待 1=首次收缩 2=首次到位后等待 3=二次收缩 4=收缩完成
	private float _stageTimer;
	private Rect2 _bounds;
	private float _uiRefreshTimer;
	private string _lastStatus = "";

	private Label _titleLabel;
	private Label _statusLabel;
	private RichTextLabel _feed;
	private Control _resultRoot;
	private Label _resultTitle;
	private Label _resultBody;

	public bool Started => _started;
	public bool EntryActive => _entryActive;
	public bool EntrySettling => _entrySettle > 0f;
	public bool BattleActive => _battleActive;
	public bool Finished => _finished;
	public double CurrentSimTime => _simTime;
	public int FighterCount => _fighters.Count;
	public Rect2 CurrentBounds => _bounds;
	public string WinnerFaction { get; private set; } = "";
	public IReadOnlyList<Ball> Fighters => _fighters;
	public string ResultTitleText => _resultTitle?.Text ?? "";
	public string ResultBodyText => _resultBody?.Text ?? "";
	public string StatusText => _statusLabel?.Text ?? "";

	public override void _Ready() {
		// 墙壁与 UI 已写入 scenes/决斗场.tscn；这里只取节点引用，运行时随缩圈/状态更新。
		for (int i = 0; i < 4; i++) {
			var wall = GetNode<AnimatableBody2D>($"Wall{i}");
			_walls[i] = wall;
			_wallRects[i] = wall.GetNode<CollisionShape2D>("CollisionShape2D").Shape as RectangleShape2D;
		}
		_titleLabel = GetNode<Label>("DuelUI/Title");
		_statusLabel = GetNode<Label>("DuelUI/Status");
		_feed = GetNode<RichTextLabel>("DuelUI/Feed");
		_resultRoot = GetNode<Control>("DuelUI/Result");
		_resultTitle = GetNode<Label>("DuelUI/Result/ResultTitle");
		_resultBody = GetNode<Label>("DuelUI/Result/ResultBody");
		_bounds = InitialBounds;
		GlData.Instance.Log += OnGlDataLog;
		ApplyBounds();
	}

	public override void _ExitTree() {
		GlData.Instance?.Log -= OnGlDataLog;
	}

	/// <summary>
	/// 由 Main 在年满转场黑幕全黑时调用：选取参战名单、把球从大世界搬入决斗场并摆好位置。
	/// deferBattle=true 时参战球先停在场外待命（冻结），由 BeginEntry 播放入场动画，动画结束自动开战；
	/// deferBattle=false 时直接摆到席位并立即开战。
	/// </summary>
	public void Start(CanvasGroup map, StaticBody2D gameplayRoot, bool deferBattle = false) {
		if (_started) return;
		_movie = OS.HasFeature("movie");
		_started = true;
		_battleActive = false;
		_entryActive = false;
		_entryElapsed = 0f;
		_entrySettle = 0f;
		_simTime = 0f;
		_stage = 0;
		_stageTimer = 0f;
		_bounds = InitialBounds;
		GlData.DuelActive = true;
		_fighters.Clear();
		_feedLines.Clear();
		if (_feed is not null) _feed.Text = "";
		_lastStatus = "";

		var roles = new Dictionary<Ball, string>();
		var roster = SelectRosterWithRoles(GlData.活跃武者, roles);
		_entryRoles.Clear();
		for (int i = 0; i < roster.Count; i++) {
			_entryRoles.Add(roles.TryGetValue(roster[i], out var role) ? role : "入场");
		}

		// 先把参战球从地图取出（触发 _ExitTree：UnregisterBall / 清空提示池）。
		for (int i = 0; i < roster.Count; i++) {
			var ball = roster[i];
			if (ball is null || !GodotObject.IsInstanceValid(ball) || ball.GetParent() != map) continue;
			ball.SetAnnouncementDim(false);
			map.RemoveChild(ball);
			_fighters.Add(ball);
		}

		// 大世界整体离场：静止墙、地图、未参战球、传承/禁地/机缘全部随父节点退出树，不再处理也不再碰撞。
		if (gameplayRoot is not null && GodotObject.IsInstanceValid(gameplayRoot)) {
			gameplayRoot.GetParent()?.RemoveChild(gameplayRoot);
			gameplayRoot.QueueFree();
		}

		// 参战球加入决斗场并重新登记为活跃武者。
		for (int i = 0; i < _fighters.Count; i++) {
			var ball = _fighters[i];
			AddChild(ball);
			GlData.活跃武者.Remove(ball);
			GlData.RegisterBall(ball);
		}
		PlaceFighters(atEntryStarts: deferBattle);
		ApplyBounds();
		if (deferBattle) {
			UpdateStatusUI(force: true);
			QueueRedraw();
		} else {
			BeginBattle();
		}
	}

	/// <summary>
	/// 转场黑幕开始淡出、决斗场显露时调用：参战球从场外依次飞入各自席位（带拖尾星光与落位光环），
	/// 全员就位并短暂停顿后自动解除冻结、赋予入场方向初速正式开战。
	/// </summary>
	public void BeginEntry() {
		if (!_started || _battleActive || _entryActive || _finished) return;
		_entryActive = true;
		_entryElapsed = 0f;
		_entrySettle = 0f;
		for (int i = 0; i < _fighters.Count; i++) {
			_entryLaunched[i] = false;
			_entryLanded[i] = false;
			_entryTrailTimers[i] = 0f;
			var ball = _fighters[i];
			if (ball is null || !GodotObject.IsInstanceValid(ball) || ball.已死 || ball.IsQueuedForDeletion()) continue;
			if (i < _entryStarts.Count) {
				ball.GlobalPosition = _entryStarts[i];
				ball.ResetPhysicsInterpolation();
			}
		}
		UpdateStatusUI(force: true);
		QueueRedraw();
	}

	private void UpdateEntry(float dt) {
		_entryElapsed += dt;
		bool allDone = true;
		var center = new Vector2(CenterX, CenterY);
		for (int i = 0; i < _fighters.Count; i++) {
			var ball = _fighters[i];
			if (ball is null || !GodotObject.IsInstanceValid(ball) || ball.已死 || ball.IsQueuedForDeletion()) continue;
			float delay = i < _entryDelays.Count ? _entryDelays[i] : 0f;
			float duration = i < _entryDurations.Count ? Mathf.Max(_entryDurations[i], 0.01f) : 0.6f;
			float local = _entryElapsed - delay;
			if (local < 0f) {
				allDone = false;
				continue;
			}
			if (!_entryLaunched[i]) {
				_entryLaunched[i] = true;
				AddEntryFeed(i);
				ball.PlayGlowPulse();
				VisualFx.Spawn(ball.GlobalPosition, ball.BodyColor);
			}
			Vector2 start = i < _entryStarts.Count ? _entryStarts[i] : center;
			Vector2 target = i < _entryTargets.Count ? _entryTargets[i] : ball.GlobalPosition;
			float t = Mathf.Clamp(local / duration, 0f, 1f);
			if (t < 1f) {
				allDone = false;
				// 缓出三次方 + 轻微弧线：从场外滑入席位，同时留下星芒拖尾。
				float eased = 1f - Mathf.Pow(1f - t, 3f);
				Vector2 delta = target - start;
				Vector2 perp = delta.LengthSquared() > 1f ? new Vector2(-delta.Y, delta.X).Normalized() : Vector2.Zero;
				float arc = Mathf.Sin(Mathf.Pi * t) * (i % 2 == 0 ? 12f : -12f);
				Vector2 pos = start.Lerp(target, eased) + perp * arc;
				ball.GlobalPosition = pos;
				ball.ResetPhysicsInterpolation();
				_entryTrailTimers[i] -= dt;
				if (_entryTrailTimers[i] <= 0f && t > 0.05f) {
					_entryTrailTimers[i] = EntryTrailInterval;
					VisualFx.Friendly(pos, ball.BodyColor, false);
				}
			} else if (!_entryLanded[i]) {
				_entryLanded[i] = true;
				ball.GlobalPosition = target;
				ball.ResetPhysicsInterpolation();
				ball.PlayGlowPulse();
				VisualFx.Pickup(target, ball.BodyColor);
			}
		}
		if (allDone) {
			_entryActive = false;
			_entrySettle = EntrySettleDelay;
		}
	}

	private void AddEntryFeed(int index) {
		if (index < 0 || index >= _fighters.Count) return;
		var ball = _fighters[index];
		if (ball is null || !GodotObject.IsInstanceValid(ball)) return;
		string role = index < _entryRoles.Count ? _entryRoles[index] : "入场";
		string realm = ball.禁忌 ? 设定.禁忌境界名 : ball.RealmName;
		string hex = ball.BodyColor.ToHtml(false);
		AddFeedLine($"{role}  [color=#{hex}]{ball.名字}[/color]【{realm}】入场");
	}

	private void AddFeedLine(string line) {
		if (string.IsNullOrEmpty(line)) return;
		_feedLines.Add(line);
		while (_feedLines.Count > FeedMaxLines) _feedLines.RemoveAt(0);
		if (_feed is not null) _feed.Text = string.Join("\n", _feedLines);
	}

	private Vector2 ComputeEntryStart(Vector2 target, Vector2 dir) {
		if (dir.LengthSquared() < 0.0001f) return new Vector2(target.X, -EntryOffscreenMargin);
		dir = dir.Normalized();
		float maxX = 1920f + EntryOffscreenMargin;
		float maxY = 1080f + EntryOffscreenMargin;
		float tx = float.MaxValue;
		if (dir.X < -0.0001f) tx = Mathf.Min(tx, (-EntryOffscreenMargin - target.X) / dir.X);
		else if (dir.X > 0.0001f) tx = Mathf.Min(tx, (maxX - target.X) / dir.X);
		if (dir.Y < -0.0001f) tx = Mathf.Min(tx, (-EntryOffscreenMargin - target.Y) / dir.Y);
		else if (dir.Y > 0.0001f) tx = Mathf.Min(tx, (maxY - target.Y) / dir.Y);
		if (tx == float.MaxValue || tx <= 0f) tx = 600f;
		return target + dir * tx;
	}

	private void FinishEntryImmediate() {
		for (int i = 0; i < _fighters.Count; i++) {
			var ball = _fighters[i];
			if (ball is null || !GodotObject.IsInstanceValid(ball) || ball.已死 || ball.IsQueuedForDeletion()) continue;
			if (i < _entryTargets.Count) {
				ball.GlobalPosition = _entryTargets[i];
				ball.ResetPhysicsInterpolation();
			}
		}
		_entryActive = false;
		_entrySettle = 0f;
	}

	/// <summary>转场结束、画面完全显现后调用：解冻参战球并按各自入场方向赋予初速，正式开战计时。</summary>
	public void BeginBattle() {
		if (!_started || _battleActive) return;
		if (_entryActive) FinishEntryImmediate();
		_entryActive = false;
		_entrySettle = 0f;
		_battleActive = true;
		for (int i = 0; i < _fighters.Count; i++) {
			var ball = _fighters[i];
			if (ball is null || !GodotObject.IsInstanceValid(ball) || ball.已死 || ball.IsQueuedForDeletion()) continue;
			ball.Freeze = false;
			ball.Sleeping = false;
			ball.LinearVelocity = i < _spawnVelocities.Count ? _spawnVelocities[i] : Vector2.Zero;
			ball.ResetPhysicsInterpolation();
		}
		UpdateStatusUI(force: true);
		QueueRedraw();
	}

	public static List<Ball> SelectRoster(IReadOnlyList<Ball> active) => SelectRosterWithRoles(active, null);

	/// <summary>选出四色各 3 名（境界/攻击/当前生命之选，去重）与全部禁忌；roles 记录每名入选者的席位标签。</summary>
	private static List<Ball> SelectRosterWithRoles(IReadOnlyList<Ball> active, Dictionary<Ball, string> roles) {
		var roster = new List<Ball>(16);
		var picked = new HashSet<Ball>();
		for (int f = 0; f < Factions.Length; f++) {
			string faction = Factions[f];
			var pool = new List<Ball>(4);
			for (int i = 0; i < active.Count; i++) {
				var ball = active[i];
				if (ball is null || !GodotObject.IsInstanceValid(ball) || ball.已死 || ball.禁忌 || ball.身份 != faction || !ball.IsInsideTree()) continue;
				pool.Add(ball);
			}
			if (pool.Count == 0) continue;
			AddBest(pool, picked, roster, CompareRealm, roles, $"{faction}方·境界之选");
			AddBest(pool, picked, roster, CompareAttack, roles, $"{faction}方·攻击之选");
			AddBest(pool, picked, roster, CompareLife, roles, $"{faction}方·生命之选");
		}
		for (int i = 0; i < active.Count; i++) {
			var ball = active[i];
			if (ball is null || !GodotObject.IsInstanceValid(ball) || ball.已死 || !ball.禁忌 || !ball.IsInsideTree()) continue;
			if (picked.Add(ball)) {
				roster.Add(ball);
				if (roles is not null) roles[ball] = $"{设定.禁忌境界名}入场";
			}
		}
		return roster;
	}

	private static void AddBest(List<Ball> pool, HashSet<Ball> picked, List<Ball> roster, Comparison<Ball> better,
		Dictionary<Ball, string> roles, string tag) {
		Ball best = null;
		for (int i = 0; i < pool.Count; i++) {
			var candidate = pool[i];
			if (picked.Contains(candidate)) continue;
			if (best is null || better(candidate, best) < 0) best = candidate;
		}
		if (best is null) return;
		if (picked.Add(best)) {
			roster.Add(best);
			if (roles is not null) roles[best] = tag;
		}
	}

	// 比较器约定：返回负数者优先（更优）。并列按活跃武者顺序保持稳定。
	private static int CompareRealm(Ball a, Ball b) {
		int c = ((int)b.境界).CompareTo((int)a.境界);
		if (c != 0) return c;
		double ra = a.修为上限 > 0 ? a.修为 / a.修为上限 : 0.0;
		double rb = b.修为上限 > 0 ? b.修为 / b.修为上限 : 0.0;
		c = rb.CompareTo(ra);
		if (c != 0) return c;
		c = b.累计修为.CompareTo(a.累计修为);
		if (c != 0) return c;
		return b.修为.CompareTo(a.修为);
	}

	private static int CompareAttack(Ball a, Ball b) {
		int c = b.攻击.CompareTo(a.攻击);
		if (c != 0) return c;
		return CompareRealm(a, b);
	}

	private static int CompareLife(Ball a, Ball b) {
		int c = b.生命.CompareTo(a.生命);
		if (c != 0) return c;
		c = b.生命上限.CompareTo(a.生命上限);
		if (c != 0) return c;
		return CompareRealm(a, b);
	}

	private void PlaceFighters(bool atEntryStarts) {
		int n = _fighters.Count;
		_spawnVelocities.Clear();
		_entryStarts.Clear();
		_entryTargets.Clear();
		_entryDelays.Clear();
		_entryDurations.Clear();
		_entryTrailTimers.Clear();
		_entryLaunched.Clear();
		_entryLanded.Clear();
		for (int i = 0; i < n; i++) {
			_spawnVelocities.Add(Vector2.Zero);
			_entryStarts.Add(Vector2.Zero);
			_entryTargets.Add(Vector2.Zero);
			_entryDelays.Add(0f);
			_entryDurations.Add(0.6f);
			_entryTrailTimers.Add(0f);
			_entryLaunched.Add(false);
			_entryLanded.Add(false);
		}
		var center = new Vector2(CenterX, CenterY);
		for (int f = 0; f < Factions.Length; f++) {
			string faction = Factions[f];
			int slot = 0;
			for (int i = 0; i < _fighters.Count; i++) {
				var ball = _fighters[i];
				if (ball.禁忌 || ball.身份 != faction) continue;
				Vector2 pos = FactionSlots[f][Mathf.Min(slot, FactionSlots[f].Length - 1)];
				Vector2 dir = (center - pos).Normalized().Rotated((slot - 1) * 0.16f + (f - 1.5f) * 0.05f);
				_spawnVelocities[i] = dir * InitialBallSpeed;
				_entryTargets[i] = pos;
				// 自席位外侧方向（屏幕外）飞入：同阵营三席按顺序错峰入场。
				Vector2 outward = (pos - center).Normalized();
				_entryStarts[i] = ComputeEntryStart(pos, outward);
				_entryDelays[i] = f * 0.22f + slot * 0.12f;
				_entryDurations[i] = 0.62f + slot * 0.03f;
				PlaceBallDeferred(i, ball, atEntryStarts ? _entryStarts[i] : pos, dir * InitialBallSpeed);
				slot++;
			}
		}
		int tabooCount = 0;
		for (int i = 0; i < _fighters.Count; i++) if (_fighters[i].禁忌) tabooCount++;
		int tabooIndex = 0;
		for (int i = 0; i < _fighters.Count; i++) {
			var ball = _fighters[i];
			if (!ball.禁忌) continue;
			Vector2 pos = new Vector2(CenterX, CenterY);
			Vector2 dir = new Vector2(1f, 0f).Rotated(0.55f + tabooIndex * 1.13f);
			if (tabooCount > 1) {
				float angle = Mathf.Tau * tabooIndex / tabooCount + 0.35f;
				pos = new Vector2(CenterX + Mathf.Cos(angle) * 150f, CenterY + Mathf.Sin(angle) * 115f);
				dir = (center - pos).Normalized().Rotated(0.45f + tabooIndex * 0.37f);
			}
			_spawnVelocities[i] = dir * TabooBallSpeed;
			_entryTargets[i] = pos;
			float lateral = (tabooIndex - (tabooCount - 1) * 0.5f) * 140f;
			_entryStarts[i] = new Vector2(CenterX + lateral, -EntryOffscreenMargin - 20f - (tabooIndex % 2) * 50f);
			_entryDelays[i] = 0.94f + tabooIndex * 0.16f;
			_entryDurations[i] = 0.84f;
			PlaceBallDeferred(i, ball, atEntryStarts ? _entryStarts[i] : pos, dir * TabooBallSpeed);
			tabooIndex++;
		}
	}

	/// <summary>摆好参战球位置并保持冻结待机，记录开战初速（BeginBattle 时恢复）。</summary>
	private void PlaceBallDeferred(int index, Ball ball, Vector2 pos, Vector2 velocity) {
		if (index >= 0 && index < _spawnVelocities.Count) _spawnVelocities[index] = velocity;
		ball.Freeze = true;
		ball.Sleeping = true;
		ball.LinearVelocity = Vector2.Zero;
		ball.GlobalPosition = pos;
		ball.ResetPhysicsInterpolation();
	}

	private void ApplyBounds() {
		if (_bounds.Size.X <= 0f || _bounds.Size.Y <= 0f) return;
		float l = _bounds.Position.X;
		float t = _bounds.Position.Y;
		float r = l + _bounds.Size.X;
		float b = t + _bounds.Size.Y;
		float cx = (l + r) * 0.5f;
		float cy = (t + b) * 0.5f;
		float th = WallThickness;
		SetWall(0, new Vector2(l - th * 0.5f, cy), new Vector2(th, _bounds.Size.Y + th * 2f));
		SetWall(1, new Vector2(r + th * 0.5f, cy), new Vector2(th, _bounds.Size.Y + th * 2f));
		SetWall(2, new Vector2(cx, t - th * 0.5f), new Vector2(_bounds.Size.X + th * 2f, th));
		SetWall(3, new Vector2(cx, b + th * 0.5f), new Vector2(_bounds.Size.X + th * 2f, th));
		GlData.DuelBounds = _bounds;
		QueueRedraw();
	}

	private void SetWall(int i, Vector2 position, Vector2 size) {
		var wall = _walls[i];
		if (wall is null || !GodotObject.IsInstanceValid(wall)) return;
		wall.Position = position;
		if (_wallRects[i] is not null) _wallRects[i].Size = size;
	}

	/// <summary>测试/工具用：立即结算为指定胜者（faction 为空则平局/无人）。</summary>
	public void ForceFinish(string faction = null) => FinishDuel(faction);

	public override void _PhysicsProcess(double delta) {
		if (!_started || !_battleActive || _finished) return;
		float dt = (float)delta;
		_simTime += dt;
		UpdateShrink(dt);
		EnforceBounds();
		ClampSpeeds();
	}

	private void UpdateShrink(float dt) {
		if (_simTime < ShrinkDelay) return;
		if (_stage == 0) {
			_stage = 1;
			return;
		}
		if (_stage == 2) {
			_stageTimer += dt;
			if (_stageTimer >= Stage2Wait) {
				_stage = 3;
				_stageTimer = 0f;
			}
			return;
		}
		if (_stage == 4) return;
		float speed = _stage == 1 ? Stage1ShrinkSpeed : Stage2ShrinkSpeed;
		float targetW = _stage == 1 ? Stage1Width : Stage2Width;
		float targetH = _stage == 1 ? Stage1Height : Stage2Height;
		float remaining = Mathf.Min(dt, FixedStep);
		float shrink = speed * remaining;
		float w = Mathf.Max(targetW, _bounds.Size.X - shrink * 2f);
		float h = Mathf.Max(targetH, _bounds.Size.Y - shrink * 2f);
		if (Mathf.IsEqualApprox(w, _bounds.Size.X) && Mathf.IsEqualApprox(h, _bounds.Size.Y)) {
			AdvanceShrinkStage();
			return;
		}
		_bounds = new Rect2(CenterX - w * 0.5f, CenterY - h * 0.5f, w, h);
		ApplyBounds();
		if (Mathf.IsEqualApprox(w, targetW) && Mathf.IsEqualApprox(h, targetH)) {
			AdvanceShrinkStage();
		}
	}

	private void AdvanceShrinkStage() {
		if (_stage == 1) {
			_stage = 2;
			_stageTimer = 0f;
		} else if (_stage == 3) {
			_stage = 4;
		}
	}

	public override void _Process(double delta) {
		if (!_started) return;
		float dt = (float)delta;
		if (_finished) {
			_finishElapsed += dt;
			if (_movie && _finishElapsed >= ResultExitDelay) {
				_finished = false;
				GetTree().Quit();
			}
			return;
		}
		if (_entryActive) {
			UpdateEntry(dt);
			UpdateStatusUI();
			QueueRedraw();
			return;
		}
		if (_entrySettle > 0f) {
			_entrySettle -= dt;
			if (_entrySettle <= 0f) {
				BeginBattle();
			} else {
				UpdateStatusUI();
				QueueRedraw();
			}
			return;
		}
		if (!_battleActive) {
			UpdateStatusUI();
			QueueRedraw();
			return;
		}
		CheckDuelEnd();
		if (!_finished) {
			_uiRefreshTimer -= dt;
			if (_uiRefreshTimer <= 0f) {
				_uiRefreshTimer = 0.12f;
				UpdateStatusUI();
			}
			QueueRedraw();
		}
	}

	/// <summary>安全网：只处理真正逃出墙外的球（正常碰撞与轻微穿透交给物理墙），并给一个向内初速，避免与物理解算冲突导致速度爆炸。</summary>
	private void EnforceBounds() {
		float escapeMargin = WallThickness + BallRadius;
		float escapeLeft = _bounds.Position.X - escapeMargin;
		float escapeRight = _bounds.Position.X + _bounds.Size.X + escapeMargin;
		float escapeTop = _bounds.Position.Y - escapeMargin;
		float escapeBottom = _bounds.Position.Y + _bounds.Size.Y + escapeMargin;
		float inset = BallRadius + 2f;
		float left = _bounds.Position.X + inset;
		float right = _bounds.Position.X + _bounds.Size.X - inset;
		float top = _bounds.Position.Y + inset;
		float bottom = _bounds.Position.Y + _bounds.Size.Y - inset;
		Vector2 center = new(CenterX, CenterY);
		for (int i = 0; i < _fighters.Count; i++) {
			var ball = _fighters[i];
			if (ball is null || !GodotObject.IsInstanceValid(ball) || ball.已死 || ball.IsQueuedForDeletion() || ball.Freeze) continue;
			Vector2 p = ball.GlobalPosition;
			if (p.X >= escapeLeft && p.X <= escapeRight && p.Y >= escapeTop && p.Y <= escapeBottom) continue;
			p.X = Mathf.Clamp(p.X, left, right);
			p.Y = Mathf.Clamp(p.Y, top, bottom);
			Vector2 inward = (center - p);
			if (inward.LengthSquared() < 1f) inward = Vector2.Up;
			inward = inward.Normalized();
			ball.GlobalPosition = p;
			ball.LinearVelocity = inward * InitialBallSpeed;
			ball.ResetPhysicsInterpolation();
		}
	}

	private void ClampSpeeds() {
		const float maxSpeed = 900f;
		for (int i = 0; i < _fighters.Count; i++) {
			var ball = _fighters[i];
			if (ball is null || !GodotObject.IsInstanceValid(ball) || ball.已死 || ball.IsQueuedForDeletion() || ball.Freeze) continue;
			Vector2 v = ball.LinearVelocity;
			float sp = v.Length();
			if (sp > maxSpeed) ball.LinearVelocity = v * (maxSpeed / sp);
		}
	}

	private void CheckDuelEnd() {
		if (_finished) return;
		int aliveTotal = 0;
		int aliveTaboo = 0;
		string faction = null;
		bool multiFaction = false;
		for (int i = 0; i < _fighters.Count; i++) {
			var ball = _fighters[i];
			if (ball is null || !GodotObject.IsInstanceValid(ball) || ball.已死 || ball.IsQueuedForDeletion()) continue;
			aliveTotal++;
			if (ball.禁忌) {
				aliveTaboo++;
				continue;
			}
			if (faction is null) faction = ball.身份;
			else if (faction != ball.身份) multiFaction = true;
		}
		if (aliveTotal == 0) {
			FinishDuel(null);
			return;
		}
		if (aliveTaboo == aliveTotal) {
			// 禁忌之球彼此也为敌：只有决出唯一幸存的禁忌才算「禁忌独存」。
			if (aliveTotal == 1) FinishDuel(设定.禁忌阵营);
			return;
		}
		if (aliveTaboo == 0 && !multiFaction && faction is not null) {
			FinishDuel(faction);
		}
	}

	private void FinishDuel(string faction) {
		if (_finished) return;
		_finished = true;
		_finishElapsed = 0f;
		_stage = 4;
		WinnerFaction = faction ?? "";
		var survivors = new List<Ball>(_fighters.Count);
		for (int i = 0; i < _fighters.Count; i++) {
			var ball = _fighters[i];
			if (ball is null || !GodotObject.IsInstanceValid(ball) || ball.已死 || ball.IsQueuedForDeletion()) continue;
			ball.Freeze = true;
			ball.Sleeping = true;
			ball.LinearVelocity = Vector2.Zero;
			ball.ResetPhysicsInterpolation();
			if (faction == 设定.禁忌阵营) {
				if (ball.禁忌) survivors.Add(ball);
			} else if (!string.IsNullOrEmpty(faction)) {
				if (!ball.禁忌 && ball.身份 == faction) survivors.Add(ball);
			}
		}
		survivors.Sort(CompareDisplay);

		string title;
		Color titleColor;
		var sb = new StringBuilder(512);
		if (faction == 设定.禁忌阵营) {
			title = "禁忌独存！";
			titleColor = 设定.阵营.TryGetValue(设定.禁忌阵营, out var tabooColor) ? tabooColor : Colors.White;
			sb.AppendLine("四色俱灭，万色之敌终归尘土。");
			sb.AppendLine($"决斗用时 {_simTime:F0} 秒");
			sb.AppendLine();
			for (int i = 0; i < survivors.Count; i++) sb.AppendLine(FormatFighterLine(survivors[i]));
		} else if (!string.IsNullOrEmpty(faction)) {
			title = $"{faction}方胜利！";
			titleColor = 设定.阵营.TryGetValue(faction, out var factionColor) ? factionColor : Colors.White;
			sb.AppendLine($"存活的{faction}方武者（{survivors.Count} 名）：");
			for (int i = 0; i < survivors.Count; i++) sb.AppendLine(FormatFighterLine(survivors[i]));
			sb.AppendLine();
			sb.AppendLine($"决斗用时 {_simTime:F0} 秒");
		} else {
			title = _fighters.Count == 0 ? "无人入场" : "同归于尽！";
			titleColor = Colors.White;
			sb.AppendLine(_fighters.Count == 0 ? "本局没有武者进入决斗场。" : "四色武者与禁忌尽数陨落，本场决斗无胜者。");
			sb.AppendLine($"决斗用时 {_simTime:F0} 秒");
		}
		_resultTitle.Text = title;
		_resultTitle.AddThemeColorOverride("font_color", titleColor);
		_resultBody.Text = sb.ToString();
		_resultRoot.Visible = true;
		UpdateStatusUI(force: true);
	}

	private static int CompareDisplay(Ball a, Ball b) {
		int c = CompareRealm(a, b);
		if (c != 0) return c;
		return b.生命.CompareTo(a.生命);
	}

	private static string FormatFighterLine(Ball b) {
		string realm = b.禁忌 ? 设定.禁忌境界名 : b.RealmName;
		return $"{b.名字}【{realm}】  生命 {b.生命}/{b.生命上限}  攻击 {b.攻击:F1}  资质 {b.资质:F1}  杀敌 {b.击杀数}";
	}

	private void UpdateStatusUI(bool force = false) {
		int red = 0, yellow = 0, blue = 0, green = 0, taboo = 0;
		for (int i = 0; i < _fighters.Count; i++) {
			var ball = _fighters[i];
			if (ball is null || !GodotObject.IsInstanceValid(ball) || ball.已死 || ball.IsQueuedForDeletion()) continue;
			if (ball.禁忌) {
				taboo++;
				continue;
			}
			switch (ball.身份) {
				case "红": red++; break;
				case "黄": yellow++; break;
				case "蓝": blue++; break;
				case "绿": green++; break;
			}
		}
		int total = red + yellow + blue + green + taboo;
		float w = _bounds.Size.X;
		float h = _bounds.Size.Y;
		string phase;
		if (_finished) {
			phase = "决斗结束";
		} else if (!_started) {
			phase = "";
		} else if (_entryActive) {
			int landed = 0;
			for (int i = 0; i < _entryLanded.Count && i < _fighters.Count; i++) {
				if (_entryLanded[i]) landed++;
			}
			phase = $"武者入场 {landed}/{_fighters.Count} · 即将开战";
		} else if (_entrySettle > 0f) {
			phase = "诸强就位 · 一触即发";
		} else if (!_battleActive) {
			phase = "武者入场 · 即将开战";
		} else if (_simTime < ShrinkDelay) {
			phase = $"场地 {w:F0}×{h:F0} · {Mathf.CeilToInt(ShrinkDelay - _simTime)} 秒后收缩";
		} else {
			phase = _stage switch {
				0 or 1 => $"场地收缩中 {w:F0}×{h:F0}",
				2 => $"场地 {w:F0}×{h:F0} · {Mathf.CeilToInt(Mathf.Max(0f, Stage2Wait - _stageTimer))} 秒后继续收缩",
				3 => $"场地加速收缩 {w:F0}×{h:F0}",
				_ => $"场地已收至 {w:F0}×{h:F0}"
			};
		}
		string text = $"存活 {total}  ·  红 {red}  黄 {yellow}  蓝 {blue}  绿 {green}  禁忌 {taboo}    |    {phase}";
		if (force || text != _lastStatus) {
			_lastStatus = text;
			_statusLabel.Text = text;
		}
	}

	private static readonly System.Text.RegularExpressions.Regex FontSizeTagRegex = new(@"\[/?font_size(?:=\d+)?\]", System.Text.RegularExpressions.RegexOptions.Compiled);

	/// <summary>供界面/测试复用的日志 BBCode 字号清洗：去掉 font_size 开闭标签，保留颜色等其余标签。</summary>
	public static string StripFontSizeTags(string text) => string.IsNullOrEmpty(text) ? "" : FontSizeTagRegex.Replace(text, "");

	private void OnGlDataLog(string text, bool announcement = false) {
		if (!_started || _finished || string.IsNullOrEmpty(text)) return;
		// 剔除日志里为右侧纪事硬编码的字号标签（避免覆盖决斗场 feed 的 16 号排版），保留颜色标签。
		string line = StripFontSizeTags(text);
		line = line.Replace("\r", "").Replace("\n", "  ").Trim();
		if (line.Length == 0) return;
		AddFeedLine(line);
	}

	public override void _Draw() {
		if (!_started || _bounds.Size.X <= 0f || _bounds.Size.Y <= 0f) return;
		float pulse = 0.5f + 0.5f * Mathf.Sin(_simTime * 2.4f);
		bool urgent = _stage >= 3 && _bounds.Size.X <= Stage2Width + 2f;
		Color baseColor = urgent ? BorderHot : BorderGold;
		Color inner = new(baseColor.R, baseColor.G, baseColor.B, 0.58f + 0.24f * pulse);
		Color glow = new(1f, 0.86f, 0.56f, 0.09f + 0.07f * pulse);
		DrawRect(_bounds, glow, false, 14f);
		DrawRect(_bounds, inner, false, 3f);
		float c = 30f;
		float th = 3.5f;
		Color gold = new(1f, 0.88f, 0.60f, 0.92f);
		Vector2 p = _bounds.Position;
		Vector2 s = _bounds.Size;
		float o = 8f;
		DrawLine(p + new Vector2(-o, -o), p + new Vector2(c, -o), gold, th, true);
		DrawLine(p + new Vector2(-o, -o), p + new Vector2(-o, c), gold, th, true);
		Vector2 tr = new(p.X + s.X + o, p.Y - o);
		DrawLine(tr, tr + new Vector2(-c, 0f), gold, th, true);
		DrawLine(tr, tr + new Vector2(0f, c), gold, th, true);
		Vector2 bl = new(p.X - o, p.Y + s.Y + o);
		DrawLine(bl, bl + new Vector2(c, 0f), gold, th, true);
		DrawLine(bl, bl + new Vector2(0f, -c), gold, th, true);
		Vector2 br = new(p.X + s.X + o, p.Y + s.Y + o);
		DrawLine(br, br + new Vector2(-c, 0f), gold, th, true);
		DrawLine(br, br + new Vector2(0f, -c), gold, th, true);
	}
}
