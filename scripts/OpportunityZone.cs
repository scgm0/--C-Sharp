using System;
using System.Collections.Generic;
using Godot;

namespace 球武道.scripts;

/// <summary>
/// 机缘发球区：左侧（原观战指南位置）的弹珠区。
/// 每次禁地覆灭 / 禁忌陨落时投下一颗独立的「机缘小球」（见 机缘小球.cs 与 scenes/机缘小球.tscn，不池化，可同时存在多颗）。
/// 发球区负责：底部跑马灯条带采样、旋转小方块阵列参数、落格闪光/涟漪特效与状态统计；
/// 小球自身的物理下落、属性累计、常驻 Tip 与飞向机缘出生点由 机缘小球 自行驱动。
/// </summary>
public partial class OpportunityZone : Control {
	public enum 机缘类型 {
		灵机,
		慧根,
		续命,
		凝脉
	}

	private struct Segment {
		public 机缘类型 Kind;
		public bool IsBirth;
		public float Width;
		public Color Tint;

		public Segment(机缘类型 kind, bool birth, float width, Color tint) {
			Kind = kind;
			IsBirth = birth;
			Width = width;
			Tint = tint;
		}
	}

	public const float GridLeft = 6f;
	public const float GridTop = 12f;
	public const float GridWidth = 360f;
	public const float GridHeight = 264f;
	public const float PanelWidth = 372f;
	public const float PanelHeight = 308f;
	public const float BandGap = 6f;
	public const float BandHeight = 28f;
	// 格子之间的灰色隔墙宽度：落在隔墙范围内的球心会被推回最近一侧的格子内部，避免判定落在两格之间。
	public const float CellWallWidth = 5f;
	public const float BallRadius = 8f;
	// 均匀铺满整个发球区的旋转小方块阵列（8 列 × 5 行）：中心间距约 45×53px，方块边长 14px。
	// 每个方块各自绕自身中心旋转（方向/角速度/相位不同）。
	public const int PaddleCols = 8;
	public const int PaddleRows = 5;
	public const int PaddleCount = PaddleCols * PaddleRows;
	public const float PaddleBlockHalf = 7f;
	public const float Gravity = 820f;
	public const float Restitution = 0.55f;
	public const float MaxSpeed = 520f;
	private const float RollSpeed = 26f;
	public const float FlightDuration = 0.58f;
	// 落格判定点：小球下缘刚接触底部条带上沿时的球心 Y（而不是沉入条带底部才判定）。
	public const float BandTopY = GridHeight + BandGap - BallRadius;
	public const int MaxConcurrentBalls = 4;
	private const int MaxPendingBalls = 16;
	public const int TrailMaxPoints = 18;
	public const float TrailWidth = 15.5f;

	// 六条等宽条带（每条 60px，6 条合计 360 = GridWidth）：每两个属性格后接一个白色出生格。
	private const float SegmentWidth = GridWidth / 6f;

	/// <summary>第 i 段归属于哪种机缘：出生格沿用左侧属性段（这样落在白色出生格时，机缘按该属性段计算）。</summary>
	public static 机缘类型 SegmentKind(int index) {
		int i = (index % Pattern.Length + Pattern.Length) % Pattern.Length;
		int prev = (i - 1 + Pattern.Length) % Pattern.Length;
		while (Pattern[prev].IsBirth) prev = (prev - 1 + Pattern.Length) % Pattern.Length;
		return Pattern[i].IsBirth ? Pattern[prev].Kind : Pattern[i].Kind;
	}

	private static readonly Segment[] Pattern = [
		new(机缘类型.灵机, false, SegmentWidth, new Color(0.30f, 0.54f, 0.70f, 0.92f)),
		new(机缘类型.慧根, false, SegmentWidth, new Color(0.72f, 0.60f, 0.30f, 0.92f)),
		new(机缘类型.续命, true, SegmentWidth, new Color(0.96f, 0.97f, 1.0f, 0.95f)),
		new(机缘类型.续命, false, SegmentWidth, new Color(0.72f, 0.38f, 0.38f, 0.92f)),
		new(机缘类型.凝脉, false, SegmentWidth, new Color(0.52f, 0.44f, 0.74f, 0.92f)),
		new(机缘类型.凝脉, true, SegmentWidth, new Color(0.96f, 0.97f, 1.0f, 0.95f))
	];

	public struct SegmentSample {
		public bool Valid;
		public 机缘类型 Kind;
		public bool IsBirth;
		// 该段在发球区局部坐标（x ∈ [0, GridWidth]）中的起点/终点；随跑马灯滚动而变化。
		public float StartX;
		public float EndX;
		// 命中段的序号（Pattern 下标）及它在段内的本地偏移（0..SegmentWidth，随 wrapped 坐标计算）。
		public int SlotIndex;
		public float LocalX;
	}

	public struct BallRequest {
		public bool IsPercent;
		public bool HasLegacy;
		public GlData.RuinLegacySnapshot Legacy;
		public GlData.TabooLegacySnapshot TabooLegacy;
	}

	private readonly Queue<BallRequest> _pendingQueue = new(4);
	private readonly List<机缘小球> _balls = new(4);
	private Node2D _cellLayer;
	private OpportunityCell[] _cells;
	private const float BandY = GridTop + GridHeight + BandGap;
	private float _rollCarry;
	private float _time;
	private int _ballsFinished;
	private int _fluxCount;
	private int _oppsSpawned;
	private Control _clip;
	private Label _statusLabel;
	private PackedScene _ballScene;

	private const float LandFlashDuration = 0.30f;

	public float Time => _time;
	public int PendingBalls => _pendingQueue.Count;
	public bool IsBallActive => _balls.Count > 0;
	public bool IsFlightActive {
		get {
			for (int i = 0; i < _balls.Count; i++) {
				var b = _balls[i];
				if (b is not null && GodotObject.IsInstanceValid(b) && b.IsFlying) return true;
			}
			return false;
		}
	}
	public int ActiveBallCount => _balls.Count;
	public int BallsFinished => _ballsFinished;
	public int FluxCount => _fluxCount;
	public int OpportunitiesSpawned => _oppsSpawned;
	public float RollShift => _rollCarry % GridWidth;
	public Vector2 CurrentBallPosition => FirstBall()?.BallPosition ?? Vector2.Zero;
	public Vector2 CurrentBallGlobalPosition {
		get {
			var b = FirstBall();
			return b is not null ? b.BallGlobalPosition : GlobalPosition;
		}
	}
	public 机缘小球 FirstBall() {
		for (int i = 0; i < _balls.Count; i++) {
			var b = _balls[i];
			if (b is not null && GodotObject.IsInstanceValid(b)) return b;
		}
		return null;
	}
	public IReadOnlyList<机缘小球> Balls => _balls;
	public float BallTipFontSize => FirstBall()?.TipFontSize ?? 0f;
	public string BallTipText => FirstBall()?.TipText ?? "";
	public bool IsPercentBall => FirstBall()?.IsPercent ?? false;
	public bool CurrentHasLegacy => FirstBall()?.HasLegacy ?? false;
	public GlData.RuinLegacySnapshot CurrentLegacy => FirstBall()?.Legacy ?? default;
	public GlData.TabooLegacySnapshot CurrentTabooLegacy => FirstBall()?.TabooLegacy ?? default;
	public float Initial灵机 => FirstBall()?.Initial灵机 ?? 0f;
	public float Initial慧根 => FirstBall()?.Initial慧根 ?? 0f;
	public float Initial续命 => FirstBall()?.Initial续命 ?? 0f;
	public float Initial凝脉 => FirstBall()?.Initial凝脉 ?? 0f;
	public float Initial攻击 => FirstBall()?.Initial攻击 ?? 0f;
	public bool IsFlightPercent {
		get {
			for (int i = 0; i < _balls.Count; i++) {
				var b = _balls[i];
				if (b is not null && GodotObject.IsInstanceValid(b) && b.IsFlying) return b.IsPercent;
			}
			return false;
		}
	}

	public void RecordOpportunity() {
		_oppsSpawned++;
		UpdateLabels();
	}

	/// <summary>禁地覆灭：投下一颗普通白色机缘球，初始属性由覆灭前禁地遗泽快照决定。</summary>
	public void QueueRuinBall(GlData.RuinLegacySnapshot legacy) {
		EnqueueRequest(new BallRequest { IsPercent = false, HasLegacy = true, Legacy = legacy });
	}

	/// <summary>兼容旧调用：没有携带禁地遗泽时回退到当前战场均值作为初始基准。</summary>
	public void QueueRuinBall() {
		EnqueueRequest(new BallRequest { IsPercent = false, HasLegacy = false });
	}

	/// <summary>禁忌球陨落：投下一颗彩色百分比机缘球（方案2），初始全属性由禁忌属性快照换算。</summary>
	public void QueueTabooBall(GlData.TabooLegacySnapshot legacy = default) {
		EnqueueRequest(new BallRequest { IsPercent = true, HasLegacy = false, TabooLegacy = legacy });
	}

	private void EnqueueRequest(BallRequest request) {
		// 允许多颗小球同时存在：有空位立即生成，否则排队等待空位（避免无限堆积）。
		if (_balls.Count < MaxConcurrentBalls && _pendingQueue.Count == 0) {
			SpawnBall(request);
			UpdateLabels();
			return;
		}
		if (_pendingQueue.Count >= MaxPendingBalls) return;
		_pendingQueue.Enqueue(request);
		UpdateLabels();
	}

	public void ResetZone() {
		_pendingQueue.Clear();
		if (_cells is not null) {
			for (int i = 0; i < _cells.Length; i++) _cells[i]?.ClearFeedback();
		}
		_ballsFinished = 0;
		_fluxCount = 0;
		_oppsSpawned = 0;
		_rollCarry = 0f;
		for (int i = _balls.Count - 1; i >= 0; i--) {
			var b = _balls[i];
			if (b is not null && GodotObject.IsInstanceValid(b)) b.QueueFree();
		}
		_balls.Clear();
		UpdateLabels();
		QueueRedraw();
	}

	public override void _Ready() {
		// MouseFilter=Ignore 与 Size(372×308) 已写入 scenes/main.tscn 的 OpportunityZone 节点。
		_clip = GetNodeOrNull<Control>("Clip");
		if (_clip is null) {
			_clip = new Control {
				Name = "Clip",
				Position = new Vector2(GridLeft, GridTop),
				Size = new Vector2(GridWidth, GridHeight + BandGap + BandHeight + 2f),
				ClipContents = false,
				MouseFilter = MouseFilterEnum.Ignore
			};
			AddChild(_clip);
		}
		_ballScene = GD.Load<PackedScene>("res://scenes/机缘小球.tscn");
		BuildCells();
		UpdateLabels();
	}

	/// <summary>
	/// 创建 6 段跑马灯格子的独立节点（每段一个主格 + 一个跨越界时补齐的续格）：
	/// 格子直接挂在发球区本地的 Cells 层上，按“当前可见宽度”实时重绘（底色/文字/出生格圆点/特效都以可见宽度重新排布，
	/// 跨边界时文字居中挤压、被遮部分收缩，保持连续绘制的观感）；每格左缘绘制灰色隔墙。
	/// </summary>
	private void BuildCells() {
		if (_cellLayer is not null) return;
		_cellLayer = new Node2D { Name = "Cells" };
		AddChild(_cellLayer);
		MoveChild(_cellLayer, 0);
		_cells = new OpportunityCell[Pattern.Length * 2];
		for (int i = 0; i < Pattern.Length; i++) {
			var main = new OpportunityCell { Name = $"Cell{i}" };
			_cellLayer.AddChild(main);
			main.Configure(this, i, false, SegmentKind(i), Pattern[i].IsBirth, Pattern[i].Width, Pattern[i].Tint);
			var wrap = new OpportunityCell { Name = $"Cell{i}_Wrap" };
			_cellLayer.AddChild(wrap);
			wrap.Configure(this, i, true, SegmentKind(i), Pattern[i].IsBirth, Pattern[i].Width, Pattern[i].Tint);
			wrap.Visible = false;
			_cells[i * 2] = main;
			_cells[i * 2 + 1] = wrap;
		}
		SyncCells();
	}

	/// <summary>每帧按跑马灯滚动量更新各格子节点的位置与可见宽度（从右向左）；跨边界时用续格补齐，宽度取实际可见部分。</summary>
	private void SyncCells() {
		if (_cells is null) return;
		float shift = _rollCarry % GridWidth;
		float acc = 0f;
		for (int i = 0; i < Pattern.Length; i++) {
			float w = Pattern[i].Width;
			float segX = acc - shift;
			while (segX < 0f) segX += GridWidth;
			while (segX >= GridWidth) segX -= GridWidth;
			float visible = Mathf.Min(w, GridWidth - segX);
			var main = _cells[i * 2];
			if (main is not null) {
				main.Visible = true;
				main.Position = new Vector2(GridLeft + segX, BandY);
				main.Width = visible;
			}
			float overflow = segX + w - GridWidth;
			var wrap = _cells[i * 2 + 1];
			if (wrap is not null) {
				if (overflow > 0.01f) {
					wrap.Visible = true;
					wrap.Position = new Vector2(GridLeft, BandY);
					wrap.Width = overflow;
				} else {
					wrap.Visible = false;
				}
			}
			acc += w;
		}
	}

	/// <summary>
	/// 按发球区局部 X 坐标找到滚动后所在的段及段内偏移。
	/// 与 SampleAt 使用同一套 wrapped = (_rollCarry + x) mod GridWidth 坐标，保证判定、推离隔墙、特效与绘制一致。
	/// </summary>
	private bool TryGetSegment(float x, out int slotIndex, out float localX) {
		float wrapped = Mathf.PosMod(_rollCarry + x, GridWidth);
		float acc = 0f;
		for (int i = 0; i < Pattern.Length; i++) {
			float w = Pattern[i].Width;
			if (wrapped < acc + w) {
				slotIndex = i;
				localX = wrapped - acc;
				return true;
			}
			acc += w;
		}
		slotIndex = -1;
		localX = 0f;
		return false;
	}

	/// <summary>该段主格左缘在发球区网格局部坐标中的位置（与 SyncCells 的 segX 相同）。</summary>
	private float SegmentStartX(int slotIndex) {
		float acc = 0f;
		for (int i = 0; i < slotIndex; i++) acc += Pattern[i].Width;
		return Mathf.PosMod(acc - _rollCarry, GridWidth);
	}

	/// <summary>
	/// 把落点 X 移出格子隔墙范围：隔墙绘制在每段主格左缘（OpportunityCell._Draw：本地 x ∈ [0, wall)），
	/// 跨右边界时随主格可见宽度截短（续格左缘不画隔墙）。球心落在隔墙内时，按球心偏向隔墙中线哪一侧推回相邻格子的内容区；
	/// 返回值与 SampleAt 同一坐标系（x 不在隔墙内时原样返回）。
	/// </summary>
	public float ResolveLandingX(float ballX) {
		float x = Mathf.Clamp(ballX, 0f, GridWidth - 0.01f);
		if (!TryGetSegment(x, out int slot, out float local)) return x;
		float startX = SegmentStartX(slot);
		float visible = Mathf.Min(Pattern[slot].Width, GridWidth - startX);
		float wall = Mathf.Min(CellWallWidth, visible);
		// local 与 visible 来自同一 wrapped 坐标：local < wall 必然落在主格左缘的灰隔墙内（local ≥ visible 的部分属于续格，无墙）。
		if (local < wall) {
			const float margin = 0.01f;
			return local < wall * 0.5f
				? Mathf.PosMod(startX - margin, GridWidth)
				: Mathf.PosMod(startX + wall + margin, GridWidth);
		}
		return x;
	}

	private void SpawnBall(BallRequest request) {
		if (_ballScene is null) _ballScene = GD.Load<PackedScene>("res://scenes/机缘小球.tscn");
		if (_ballScene is null) return;
		var ball = _ballScene.Instantiate<机缘小球>();
		if (ball is null) return;
		_clip.AddChild(ball);
		ball.Position = Vector2.Zero;
		_balls.Add(ball);
		ball.Start(this, request);
	}

	public override void _Process(double delta) {
		double dt = Math.Min(delta, 0.05);
		if (dt <= 0.0) return;
		_time += (float)dt;
		_rollCarry = (_rollCarry + (float)dt * RollSpeed) % GridWidth;
		for (int i = _balls.Count - 1; i >= 0; i--) {
			var b = _balls[i];
			if (b is null || !GodotObject.IsInstanceValid(b)) _balls.RemoveAt(i);
		}
		while (_pendingQueue.Count > 0 && _balls.Count < MaxConcurrentBalls) {
			BallRequest request = _pendingQueue.Dequeue();
			SpawnBall(request);
		}
		SyncCells();
		UpdateLabels();
		QueueRedraw();
	}

	/// <summary>
	/// 由 机缘小球 在落入格子（下缘接触条带上沿）瞬间调用：
	/// 直接按落格采样段（SlotIndex + LocalX，与 SampleAt 同一坐标系）找到对应格子节点，
	/// 把闪光/涟漪特效挂在该格子上（本地坐标，随格子一起滚动）；判定属于哪段与特效永远同一格。
	/// </summary>
	public void NotifyBallLanded(机缘小球 ball, SegmentSample sample, float ballX, Color ballColor) {
		bool isPercent = ball is not null && ball.IsPercent;
		Color effectColor = sample.IsBirth ? ballColor : (isPercent ? ballColor : SegmentTint(sample.Kind));
		float rippleDuration = sample.IsBirth ? 0.50f : 0.38f;
		float rippleRadius = sample.IsBirth ? 40f : 28f;
		bool applied = false;
		if (_cells is not null && sample.Valid && sample.SlotIndex >= 0 && sample.SlotIndex < Pattern.Length) {
			OpportunityCell main = _cells[sample.SlotIndex * 2];
			OpportunityCell wrap = _cells[sample.SlotIndex * 2 + 1];
			OpportunityCell cell = null;
			float localX = 0f;
			if (main is not null && main.Visible && sample.LocalX < main.Width) {
				// 段内偏移小于主格可见宽度：主格内容区（ResolveLandingX 已把落点移出左缘隔墙）。
				cell = main;
				localX = sample.LocalX;
			} else if (wrap is not null && wrap.Visible) {
				// 跨右边界被截到左侧的续格：本地偏移 = 段内偏移 - 主格可见宽度。
				cell = wrap;
				localX = sample.LocalX - (main?.Width ?? 0f);
			}
			if (cell is not null) {
				Vector2 localRipple = new(Mathf.Clamp(localX, 0f, Mathf.Max(cell.Width, 0f)), BandHeight * 0.5f);
				cell.TriggerLanding(effectColor, rippleDuration, rippleRadius, localRipple);
				applied = true;
			}
		}
		// 兜底：极端情况下（采样无效/对应格子不可用）退回到匹配采样段的主格子。
		if (!applied && _cells is not null) {
			for (int i = 0; i < _cells.Length; i += 2) {
				var cell = _cells[i];
				if (cell is null || !cell.Visible || cell.Kind != sample.Kind || cell.IsBirth != sample.IsBirth) continue;
				cell.TriggerLanding(effectColor, rippleDuration, rippleRadius, new Vector2(cell.Width * 0.5f, BandHeight * 0.5f));
				break;
			}
		}
		if (sample.IsBirth) _ballsFinished++;
		else _fluxCount++;
		UpdateLabels();
		QueueRedraw();
	}

	/// <summary>由 机缘小球 在抵达机缘出生点并生成机缘后、释放前调用。</summary>
	public void NotifyBallFinished(机缘小球 ball) {
		_balls.Remove(ball);
		UpdateLabels();
	}

	/// <summary>机缘出生点当前在 HUD 画布坐标中的位置（为飞行小球提供视觉落点）。</summary>
	public Vector2 GetOpportunityPointScreenPosition() {
		Vector2 world = Main.GetOpportunityPointPosition();
		Viewport vp = GetViewport();
		if (vp is not null) return vp.GetCanvasTransform() * world;
		return world;
	}

	/// <summary>按面板内 X 坐标采样滚动后的段落：属性格返回其机缘类型，出生格返回 IsBirth=true 与关联类型。</summary>
	public SegmentSample SampleAt(float x) {
		if (!TryGetSegment(x, out int slot, out float local)) {
			return new SegmentSample { Valid = false, IsBirth = false, Kind = 机缘类型.灵机 };
		}
		float w = Pattern[slot].Width;
		float startLocal = SegmentStartX(slot);
		机缘类型 kind;
		if (Pattern[slot].IsBirth) {
			int prev = (slot - 1 + Pattern.Length) % Pattern.Length;
			while (Pattern[prev].IsBirth) prev = (prev - 1 + Pattern.Length) % Pattern.Length;
			kind = Pattern[prev].Kind;
		} else {
			kind = Pattern[slot].Kind;
		}
		return new SegmentSample {
			Valid = true,
			IsBirth = Pattern[slot].IsBirth,
			Kind = kind,
			StartX = startLocal,
			EndX = startLocal + w,
			SlotIndex = slot,
			LocalX = local
		};
	}

	/// <summary>彩色百分比机缘球/拖尾的颜色：色相随时间循环的彩虹色（确定性、不含随机数）。</summary>
	public static Color RainbowColor(float time) {
		float hue = Mathf.PosMod(time * 0.22f, 1f);
		return Color.FromHsv(hue, 0.62f, 1f, 1f);
	}

	public static Color BallAttrColor(机缘类型 kind) {
		return kind switch {
			机缘类型.灵机 => new Color(0.48f, 0.78f, 0.96f, 1f),
			机缘类型.慧根 => new Color(0.95f, 0.82f, 0.48f, 1f),
			机缘类型.续命 => new Color(0.95f, 0.56f, 0.56f, 1f),
			机缘类型.凝脉 => new Color(0.72f, 0.62f, 0.96f, 1f),
			_ => Colors.White
		};
	}

	public static Color SegmentTint(机缘类型 kind) {
		foreach (var seg in Pattern) {
			if (!seg.IsBirth && seg.Kind == kind) return seg.Tint;
		}
		return Colors.White;
	}

	private void UpdateLabels(bool force = false) {
		if (_statusLabel is null) return;
		string status;
		if (IsFlightActive) status = "小球飞向机缘出生点…";
		else if (_balls.Count > 0) status = "小球下落中…";
		else if (_pendingQueue.Count > 0) status = $"待发球 {_pendingQueue.Count} 颗";
		else status = "静候禁地覆灭";
		if (force || _statusLabel.Text != status) _statusLabel.Text = status;
	}

	public void BindLabels(Label status) {
		_statusLabel = status;
		UpdateLabels(force: true);
	}

	public static float PaddleSpinSpeedAt(int index) {
		float mag = 1.4f + ((index * 7) % 11) * 0.08f;
		return ((index * 5 + 3) % 2 == 0) ? mag : -mag;
	}

	public static float PaddlePhaseAt(int index) {
		return ((index * 37) % 113) * (Mathf.Tau / 113f);
	}

	public override void _Draw() {
		// 底部跑马灯格子与落格碰撞特效已改由独立格子节点 OpportunityCell 绘制（特效挂在格子上随格子同步滚动）；
		// 本节点只负责绘制与网格无关的旋转小方块阵列。小球/拖尾/Tip 由子节点 机缘小球 绘制。
		float pitchX = GridWidth / PaddleCols;
		float pitchY = GridHeight / PaddleRows;
		for (int bi = 0; bi < PaddleCount; bi++) {
			int bx = bi % PaddleCols;
			int by = bi / PaddleCols;
			Vector2 blockPos = new(GridLeft + (bx + 0.5f) * pitchX, GridTop + (by + 0.5f) * pitchY);
			float angle = PaddlePhaseAt(bi) + _time * PaddleSpinSpeedAt(bi);
			DrawSetTransform(blockPos, angle, Vector2.One);
			float half = PaddleBlockHalf;
			DrawRect(new Rect2(-half, -half, half * 2f, half * 2f), new Color(0.02f, 0.03f, 0.05f, 0.55f), true);
			float inset = 1.4f;
			DrawRect(new Rect2(-half + inset, -half + inset, half * 2f - inset * 2f, half * 2f - inset * 2f), new Color(1f, 1f, 1f, 0.96f), true);
		}
		DrawSetTransform(Vector2.Zero, 0f, Vector2.One);
	}

	public static string TypeName(机缘类型 kind) {
		return kind switch {
			机缘类型.灵机 => "灵机",
			机缘类型.慧根 => "慧根",
			机缘类型.续命 => "续命",
			机缘类型.凝脉 => "凝脉",
			_ => "机缘"
		};
	}
}
