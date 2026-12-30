using System;
using Godot;

namespace 球武道.scripts;

/// <summary>小球下方的常驻身份牌：金印“道”=开道者，金冠=境界榜首，双剑=杀戮榜首，玉璧=资质榜首。
/// 牌匾居中挂在年龄标签下方，贴近底部边界时翻到境界标签上方；靠近左右边界时水平收进画面内。
/// 牌匾与球之间用细线相连，避免与属性提示、名字、境界等文字重叠。</summary>
public partial class BallBadge : Node2D {
	public const int RealmLeaderBit = 1;
	public const int KillLeaderBit = 2;
	public const int AptitudeLeaderBit = 4;

	private const float LabelBottom = 52f;
	private const float PlateGapFromLabel = 5f;
	private const float PlateHeight = 32f;
	private const float IconGap = 5f;
	private const float PlatePadX = 5f;
	private const float BelowBottom = LabelBottom + PlateGapFromLabel + PlateHeight;
	/// <summary>球心超过该全局 Y 时牌匾改挂到境界标签上方，避免被屏幕底部裁掉；决斗场按当前场地底边动态计算。</summary>
	private static float FlipAboveThresholdY => GlData.DuelActive && GlData.DuelBounds.Size.Y > 0f
		? GlData.DuelBounds.Position.Y + GlData.DuelBounds.Size.Y - 12f
		: 982f;
	private const float ArenaLeft = 424f;
	private const float ArenaRight = 1496f;
	private const float RealmLabelFallbackTop = -68f;

	private static readonly Color Gold = new(1.0f, 0.87f, 0.52f);
	private static readonly Color GoldSoft = new(1.0f, 0.92f, 0.68f);
	private static readonly Color Ink = new(0.06f, 0.05f, 0.03f, 0.95f);
	private static readonly Color CrownGold = new(0.95f, 0.79f, 0.40f);
	private static readonly Color BladeRed = new(1.0f, 0.42f, 0.40f);
	private static readonly Color Jade = new(0.44f, 0.92f, 0.80f);
	private static readonly Color JadeLight = new(0.82f, 1.0f, 0.95f);
	private static readonly Color Connector = new(0.95f, 0.82f, 0.50f, 0.42f);

	private const float SealHalfWidth = 13.0f;
	private const float CrownHalfWidth = 14.5f;
	private const float BladesHalfWidth = 11.0f;
	private const float GemHalfWidth = 10.5f;

	private enum IconKind { Seal, Crown, Blades, Gem }

	private static StyleBoxFlat _plateStyle;

	private bool _pathfinder;
	private int _leaderMask;
	private bool _above;
	private float _plateTop;
	private float _drawnCenterOffset;

	/// <summary>牌匾是否挂在境界标签上方（靠近底部边界时）。</summary>
	public bool IsAbove => _above;
	/// <summary>当前牌匾顶部相对球的局部 Y 坐标（用于属性提示避让）。</summary>
	public float PlateTop => _plateTop;
	/// <summary>当前牌匾底部相对球的局部 Y 坐标（用于属性提示避让）。</summary>
	public float PlateBottom => _plateTop + PlateHeight;
	/// <summary>当前牌匾相对于球心是否处于可见状态。</summary>
	public bool IsShowing => Visible && (_pathfinder || _leaderMask != 0);

	public void SetState(bool pathfinder, int leaderMask = 0) {
		bool show = pathfinder || leaderMask != 0;
		if (_pathfinder == pathfinder && _leaderMask == leaderMask && Visible == show) return;
		bool wasShow = Visible;
		_pathfinder = pathfinder;
		_leaderMask = leaderMask;
		Visible = show;
		SetProcess(show);
		if (show) {
			bool above = GlobalPosition.Y > FlipAboveThresholdY;
			_above = above;
			float realmTop = GetParentBall()?.GetRealmLabelTopLocal() ?? RealmLabelFallbackTop;
			_lastRealmTop = realmTop;
			_plateTop = above ? realmTop - PlateGapFromLabel - PlateHeight : BelowBottom - PlateHeight;
		}
		if (show || wasShow) NotifyParent();
		QueueRedraw();
	}

	public void ForceRefresh() {
		if (!IsShowing) return;
		_above = GlobalPosition.Y > FlipAboveThresholdY;
		float realmTop = GetParentBall()?.GetRealmLabelTopLocal() ?? RealmLabelFallbackTop;
		_lastRealmTop = realmTop;
		_plateTop = _above ? realmTop - PlateGapFromLabel - PlateHeight : BelowBottom - PlateHeight;
		QueueRedraw();
	}

	private Ball GetParentBall() => GetParent() as Ball;

	private void NotifyParent() {
		GetParentBall()?.OnBadgeLayoutChanged();
	}

	public override void _Process(double delta) {
		if (!IsShowing) return;
		bool verticalChanged = false;
		bool above = GlobalPosition.Y > FlipAboveThresholdY;
		if (above != _above) {
			_above = above;
			float realmTopNow = GetParentBall()?.GetRealmLabelTopLocal() ?? RealmLabelFallbackTop;
			_lastRealmTop = realmTopNow;
			_plateTop = above ? realmTopNow - PlateGapFromLabel - PlateHeight : BelowBottom - PlateHeight;
			verticalChanged = true;
		} else if (_above) {
			// 境界字号变化会改变“境界标签上方”位置，仅在挂上方时需要重绘。
			float top = GetParentBall()?.GetRealmLabelTopLocal() ?? RealmLabelFallbackTop;
			if (Mathf.Abs(top - _lastRealmTop) > 0.25f) {
				_lastRealmTop = top;
				_plateTop = top - PlateGapFromLabel - PlateHeight;
				verticalChanged = true;
			}
		}

		// 水平内收量取决于球当前的全局 X：球移动经过边界时必须重新计算并重绘，
		// 否则之前烘焙进绘制指令的偏移会残留，导致牌匾与球心/连接线错位。
		bool horizontalChanged = false;
		Span<IconKind> icons = stackalloc IconKind[4];
		int count = CollectIcons(icons);
		if (count > 0) {
			float contentWidth = 0f;
			for (int i = 0; i < count; i++) contentWidth += HalfWidth(icons[i]) * 2f;
			contentWidth += IconGap * (count - 1);
			float halfWidth = (contentWidth + PlatePadX * 2f) * 0.5f;
			float desiredOffset = ComputeCenterOffset(halfWidth);
			if (Mathf.Abs(desiredOffset - _drawnCenterOffset) > 0.25f) horizontalChanged = true;
		}

		if (verticalChanged) NotifyParent();
		if (verticalChanged || horizontalChanged) QueueRedraw();
	}

	/// <summary>计算牌匾为了让开左右侧栏所需施加的水平偏移量。</summary>
	private float ComputeCenterOffset(float halfWidth) {
		float globalX = GlobalPosition.X;
		float arenaLeft = GlData.DuelActive && GlData.DuelBounds.Size.X > 0f ? GlData.DuelBounds.Position.X + 6f : ArenaLeft;
		float arenaRight = GlData.DuelActive && GlData.DuelBounds.Size.X > 0f ? GlData.DuelBounds.Position.X + GlData.DuelBounds.Size.X - 6f : ArenaRight;
		float minGlobal = arenaLeft + halfWidth + 4f;
		float maxGlobal = arenaRight - halfWidth - 4f;
		if (minGlobal > maxGlobal) return 0f;
		if (globalX < minGlobal) return minGlobal - globalX;
		if (globalX > maxGlobal) return maxGlobal - globalX;
		return 0f;
	}

	private float _lastRealmTop = float.NaN;
	private static float HalfWidth(IconKind kind) => kind switch {
		IconKind.Seal => SealHalfWidth,
		IconKind.Crown => CrownHalfWidth,
		IconKind.Blades => BladesHalfWidth,
		IconKind.Gem => GemHalfWidth,
		_ => 0f
	};

	private int CollectIcons(Span<IconKind> icons) {
		int count = 0;
		if (_pathfinder) icons[count++] = IconKind.Seal;
		if ((_leaderMask & RealmLeaderBit) != 0) icons[count++] = IconKind.Crown;
		if ((_leaderMask & KillLeaderBit) != 0) icons[count++] = IconKind.Blades;
		if ((_leaderMask & AptitudeLeaderBit) != 0) icons[count++] = IconKind.Gem;
		return count;
	}

	public override void _Draw() {
		if (!_pathfinder && _leaderMask == 0) return;
		Span<IconKind> icons = stackalloc IconKind[4];
		int count = CollectIcons(icons);
		if (count == 0) return;

		float contentWidth = 0f;
		for (int i = 0; i < count; i++) contentWidth += HalfWidth(icons[i]) * 2f;
		contentWidth += IconGap * (count - 1);

		_plateStyle ??= new StyleBoxFlat {
			BgColor = new Color(0.025f, 0.035f, 0.06f, 0.84f),
			BorderColor = new Color(0.95f, 0.82f, 0.50f, 0.55f),
			BorderWidthLeft = 1,
			BorderWidthTop = 1,
			BorderWidthRight = 1,
			BorderWidthBottom = 1,
			CornerRadiusTopLeft = 10,
			CornerRadiusTopRight = 10,
			CornerRadiusBottomLeft = 10,
			CornerRadiusBottomRight = 10
		};
		float plateWidth = contentWidth + PlatePadX * 2f;
		float halfWidth = plateWidth * 0.5f;

		float realmTop = _above ? (GetParentBall()?.GetRealmLabelTopLocal() ?? RealmLabelFallbackTop) : 0f;
		_lastRealmTop = realmTop;
		float plateTop = _above ? realmTop - PlateGapFromLabel - PlateHeight : BelowBottom - PlateHeight;
		_plateTop = plateTop;

		// 水平方向收进场地可视范围（侧栏会遮住 x<420 / x>1500 的区域），避免宽牌匾被裁掉。
		// 球移动时由 _Process 检测所需偏移变化并触发重绘。
		float centerOffset = ComputeCenterOffset(halfWidth);
		_drawnCenterOffset = centerOffset;
		float plateLeft = -halfWidth + centerOffset;

		// 与球之间的细连接线，使牌匾读作挂件而不是悬浮物。
		if (_above) {
			DrawLine(new Vector2(centerOffset, plateTop + PlateHeight + 1f), new Vector2(0f, realmTop - 1f), Connector, 1.3f, true);
		} else {
			DrawLine(new Vector2(0f, LabelBottom + 1f), new Vector2(centerOffset, plateTop - 1f), Connector, 1.3f, true);
		}

		DrawStyleBox(_plateStyle, new Rect2(plateLeft, plateTop, plateWidth, PlateHeight));

		float x = plateLeft + PlatePadX;
		for (int i = 0; i < count; i++) {
			float half = HalfWidth(icons[i]);
			var center = new Vector2(x + half, plateTop + PlateHeight * 0.5f);
			switch (icons[i]) {
				case IconKind.Seal: DrawSeal(center); break;
				case IconKind.Crown: DrawCrown(center); break;
				case IconKind.Blades: DrawCrossedBlades(center); break;
				case IconKind.Gem: DrawJadeGem(center); break;
			}
			x += half * 2f + IconGap;
		}
	}

	private void DrawSeal(Vector2 center) {
		float radius = 12.5f;
		DrawCircle(center, radius, Ink, true, -1f, true);
		DrawArc(center, radius - 1.0f, 0f, Mathf.Tau, 28, Gold, 2.6f, true);
		Font font = ThemeDB.FallbackFont;
		Vector2 size = font.GetStringSize("道", HorizontalAlignment.Left, -1, 17);
		float baseline = font.GetAscent(17) - font.GetDescent(17);
		DrawString(font, new Vector2(center.X - size.X * 0.5f, center.Y + baseline * 0.5f), "道", HorizontalAlignment.Left, -1, 17, GoldSoft);
	}

	private void DrawCrown(Vector2 center) {
		Vector2[] points = [
			new(center.X - 10.5f, center.Y + 8f),
			new(center.X - 12.5f, center.Y - 6.5f),
			new(center.X - 4.5f, center.Y - 1.6f),
			new(center.X, center.Y - 11.5f),
			new(center.X + 4.5f, center.Y - 1.6f),
			new(center.X + 12.5f, center.Y - 6.5f),
			new(center.X + 10.5f, center.Y + 8f)
		];
		var outline = new Vector2[points.Length];
		for (int i = 0; i < points.Length; i++) {
			outline[i] = center + (points[i] - center) * 1.16f;
		}
		DrawColoredPolygon(outline, Ink);
		DrawColoredPolygon(points, CrownGold);
		DrawLine(new Vector2(center.X - 8f, center.Y + 5.8f), new Vector2(center.X + 8f, center.Y + 5.8f), new Color(0.35f, 0.24f, 0.08f, 0.9f), 1.9f);
	}

	private void DrawCrossedBlades(Vector2 center) {
		Vector2 a0 = new(center.X - 8.5f, center.Y + 10f);
		Vector2 a1 = new(center.X + 8.5f, center.Y - 10.5f);
		Vector2 b0 = new(center.X + 8.5f, center.Y + 10f);
		Vector2 b1 = new(center.X - 8.5f, center.Y - 10.5f);
		DrawLine(a0, a1, Ink, 5.8f, true);
		DrawLine(b0, b1, Ink, 5.8f, true);
		DrawLine(a0, a1, BladeRed, 3.2f, true);
		DrawLine(b0, b1, BladeRed, 3.2f, true);
		DrawLine(new Vector2(center.X - 8.5f, center.Y + 6f), new Vector2(center.X - 2.5f, center.Y + 9.5f), Gold, 2.6f, true);
		DrawLine(new Vector2(center.X + 8.5f, center.Y + 6f), new Vector2(center.X + 2.5f, center.Y + 9.5f), Gold, 2.6f, true);
	}

	private void DrawJadeGem(Vector2 center) {
		Vector2[] gem = [
			new(center.X, center.Y - 11f),
			new(center.X + 8.5f, center.Y),
			new(center.X, center.Y + 11f),
			new(center.X - 8.5f, center.Y)
		];
		var outline = new Vector2[gem.Length];
		for (int i = 0; i < gem.Length; i++) {
			outline[i] = center + (gem[i] - center) * 1.22f;
		}
		DrawColoredPolygon(outline, Ink);
		DrawColoredPolygon(gem, Jade);
		Vector2[] inner = [
			new(center.X, center.Y - 5.2f),
			new(center.X + 3.8f, center.Y),
			new(center.X, center.Y + 5.2f),
			new(center.X - 3.8f, center.Y)
		];
		DrawColoredPolygon(inner, JadeLight);
		DrawLine(new Vector2(center.X, center.Y - 8f), new Vector2(center.X - 2.6f, center.Y - 2.6f), new Color(1f, 1f, 1f, 0.7f), 1.4f, true);
	}
}
