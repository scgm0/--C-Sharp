using Godot;

namespace 球武道.scripts;

/// <summary>
/// 机缘发球区底部跑马灯网格的「格子」独立节点（挂在一个 Node2D 上）：
/// 格子本身随跑马灯从右向左滚动；落格闪光、竖向光束、扩散涟漪等碰撞特效均挂在本格子上（本地坐标 0..Width），
/// 随格子一起移动，不再由发球区每帧手算滚动差值修补，避免视觉与命中判定不同步。
/// </summary>
public partial class OpportunityCell : Node2D {
	[Export] public int SlotIndex;
	[Export] public bool Secondary;
	[Export] public OpportunityZone.机缘类型 Kind;
	[Export] public bool IsBirth;
	[Export] public float SegmentWidth = OpportunityZone.GridWidth / 6f;
	[Export] public Color Tint = new(0.96f, 0.97f, 1.0f, 0.95f);

	public OpportunityZone ParentZone;
	private float _width = OpportunityZone.GridWidth / 6f;
	/// <summary>当前可见宽度（由发球区每帧按跑马灯滚动裁剪后写入）；变化时立即重绘，使格子与文本按可见宽度实时重排。</summary>
	public float Width {
		get => _width;
		set {
			if (Mathf.Abs(_width - value) < 0.01f) return;
			_width = value;
			QueueRedraw();
		}
	}
	public float Height => OpportunityZone.BandHeight;

	public bool IsFlashing => _flashAge < _flashDuration;
	public bool IsRippling => _rippleAge < _rippleDuration;

	private float _flashAge = 99f;
	private float _flashDuration = 0.30f;
	private Color _flashColor = new(0.96f, 0.97f, 1.0f, 0.95f);

	private float _rippleAge = 99f;
	private float _rippleDuration = 0.4f;
	private float _rippleMaxRadius = 32f;
	private Color _rippleColor = Colors.White;
	private Vector2 _rippleLocalPos = new(30f, 17f);

	public override void _Ready() {
		Width = SegmentWidth;
		Position = Vector2.Zero;
	}

	public void Configure(OpportunityZone zone, int slotIndex, bool secondary, OpportunityZone.机缘类型 kind, bool isBirth, float width, Color tint) {
		ParentZone = zone;
		SlotIndex = slotIndex;
		Secondary = secondary;
		Kind = kind;
		IsBirth = isBirth;
		SegmentWidth = width;
		Width = width;
		Tint = tint;
		QueueRedraw();
	}

	/// <summary>格子可见范围（发球区局部坐标，含 epsilon）是否覆盖给定 X。</summary>
	public bool CoversLocal(float zoneLocalX, float epsilon = 0.5f) {
		float x = Position.X;
		return zoneLocalX >= x - epsilon && zoneLocalX <= x + Width + epsilon;
	}

	/// <summary>清除闪光/涟漪状态（重置发球区时用）。</summary>
	public void ClearFeedback() {
		_flashAge = 99f;
		_rippleAge = 99f;
		QueueRedraw();
	}

	/// <summary>触发落格反馈：整个格子亮起 + 竖向光束 + 扩散涟漪（全部为格子本地坐标）。</summary>
	public void TriggerLanding(Color color, float rippleDuration, float rippleMaxRadius, Vector2 localRipplePos) {
		_flashAge = 0f;
		_flashDuration = 0.30f;
		_flashColor = color;
		_rippleAge = 0f;
		_rippleDuration = rippleDuration;
		_rippleMaxRadius = rippleMaxRadius;
		_rippleColor = color;
		_rippleLocalPos = localRipplePos;
		QueueRedraw();
	}

	public override void _Process(double delta) {
		bool active = _flashAge < _flashDuration || _rippleAge < _rippleDuration;
		if (!active) return;
		float dt = (float)delta;
		if (_flashAge < _flashDuration) _flashAge = Mathf.Min(_flashAge + dt, _flashDuration);
		if (_rippleAge < _rippleDuration) _rippleAge = Mathf.Min(_rippleAge + dt, _rippleDuration);
		QueueRedraw();
	}

	public override void _Draw() {
		float w = Mathf.Max(Width, 0.5f);
		float h = Height;
		// 续格（Secondary）是跨出右边界后回到左侧的那一段，它的左缘不是真正格界，不能画隔墙。
		float wall = Secondary ? 0f : Mathf.Min(OpportunityZone.CellWallWidth, w);

		// 1) 格子底色：按当前可见宽度实时重绘（跨边界时可见宽变窄，文字/圆点随之重新居中，呈现被挤压的效果）。
		DrawRect(new Rect2(0f, 0f, w, h), Tint, true);
		DrawRect(new Rect2(0f, 0f, w, 1f), new Color(1f, 1f, 1f, 0.16f), true);

		// 2) 左右两格之间的灰色隔墙：画在每格左缘（跨边界续格不画），把相邻格子明确分开。
		if (wall > 0.01f) {
			DrawRect(new Rect2(0f, 0f, wall, h), new Color(0.66f, 0.70f, 0.75f, 0.98f), true);
			DrawRect(new Rect2(Mathf.Max(wall - 1f, 0f), 0f, 1f, h), new Color(0.44f, 0.48f, 0.53f, 0.92f), true);
		}

		// 内容区（右侧避让隔墙）按当前可见宽度实时居中：跨边界收缩时，文字/出生格圆点随之重新居中
		// （字号固定 12，被压进更窄的可见格子中居中显示，呈现旧实现那种被挤压的效果，而不是被裁掉）。
		float contentX = wall;
		float contentW = Mathf.Max(w - wall, 1f);
		if (IsBirth) {
			Vector2 c = new(contentX + contentW * 0.5f, h * 0.5f);
			float r = Mathf.Clamp(contentW * 0.18f, 1.6f, 3.2f);
			DrawCircle(c, r, new Color(0.05f, 0.08f, 0.14f, 0.85f));
			DrawCircle(c, r * 0.38f, Colors.White);
		} else if (contentW >= 18f) {
			// 字号固定 12：可见宽度越窄，文字在可见内容区中被挤压得越集中（水平居中），可见宽不足 18 时不画字。
			string name = OpportunityZone.TypeName(Kind);
			Font font = ThemeDB.FallbackFont;
			float avail = Mathf.Max(contentW - 2f, 1f);
			DrawString(font, new Vector2(contentX + 1f, h - 8f), name, HorizontalAlignment.Center, avail, 12, new Color(0.97f, 0.97f, 0.95f, 0.95f));
		}

		// 3) 碰撞特效：全部本地坐标（0..w），随本格子一起滚动，和格子完全同步。
		// 闪光/涟漪底色仍在整个可见宽内绘制（随宽度收缩），不越过格子边界。
		if (_flashAge < _flashDuration) {
			float t = Mathf.Clamp(_flashAge / _flashDuration, 0f, 1f);
			float remain = 1f - t;
			float a = remain * remain;
			float inset = 1f + (1f - remain) * 2f;
			Rect2 fx = new(inset, 1f, Mathf.Max(w - inset * 2f, 1f), h - 2f);
			DrawRect(fx, new Color(_flashColor.R, _flashColor.G, _flashColor.B, 0.55f * a), true);
			float edgeA = Mathf.Clamp(a * 1.5f, 0f, 1f);
			DrawRect(new Rect2(fx.Position.X, fx.Position.Y, fx.Size.X, 2.5f), new Color(1f, 1f, 1f, edgeA), true);
			DrawRect(new Rect2(fx.Position.X, fx.Position.Y + fx.Size.Y - 2.5f, fx.Size.X, 2.5f), new Color(1f, 1f, 1f, edgeA), true);
			DrawRect(fx, new Color(_flashColor.R, _flashColor.G, _flashColor.B, Mathf.Clamp(a * 0.95f, 0f, 1f)), false, 1.2f);
			float beamA = Mathf.Clamp(remain * 0.35f, 0f, 1f);
			float beamW = Mathf.Max(w * 0.36f, 8f) * (0.65f + remain * 0.45f);
			DrawRect(new Rect2((w - beamW) * 0.5f, 2f - 24f * (1f - remain), beamW, 24f), new Color(_flashColor.R, _flashColor.G, _flashColor.B, 0.25f * beamA), true);
		}
		if (_rippleAge < _rippleDuration) {
			float t = Mathf.Clamp(_rippleAge / _rippleDuration, 0f, 1f);
			float ease = 1f - (1f - t) * (1f - t);
			float radius = Mathf.Max(Mathf.Lerp(4f, _rippleMaxRadius, ease), 2f);
			float alpha = 1f - t;
			DrawArc(_rippleLocalPos, radius, 0f, Mathf.Tau, 28, new Color(_rippleColor.R, _rippleColor.G, _rippleColor.B, alpha * 0.95f), 2.2f, true);
			DrawArc(_rippleLocalPos, radius * 0.55f, 0f, Mathf.Tau, 20, new Color(_rippleColor.R, _rippleColor.G, _rippleColor.B, alpha * 0.55f), 1.4f, true);
			DrawCircle(_rippleLocalPos, Mathf.Lerp(9f, 2f, ease), new Color(1f, 1f, 1f, alpha * 0.60f));
		}
	}
}
