using System;
using Godot;

namespace 球武道.scripts;

/// <summary>小球下方的常驻身份牌：金印“道”=开道者，金冠=境界榜首，双剑=杀戮榜首，玉璧=资质榜首。
/// 牌匾居中挂在年龄标签下方，贴近底部边界时翻到境界标签上方；靠近左右边界时水平收进画面内。
/// 牌匾与球之间用细线相连，避免与属性提示、名字、境界等文字重叠。
/// 迁移到无节点球后：本类只保留常量与几何计算，实际绘制由 BallWorld 通过 RenderingServer 完成。</summary>
public static class BallBadge {
	public const int RealmLeaderBit = 1;
	public const int KillLeaderBit = 2;
	public const int AptitudeLeaderBit = 4;

	internal const float LabelBottom = 52f;
	internal const float PlateGapFromLabel = 5f;
	internal const float PlateHeight = 32f;
	internal const float IconGap = 5f;
	internal const float PlatePadX = 5f;
	internal const float BelowBottom = LabelBottom + PlateGapFromLabel + PlateHeight;
	/// <summary>球心超过该全局 Y 时牌匾改挂到境界标签上方，避免被屏幕底部裁掉；决斗场按当前场地底边动态计算。</summary>
	internal static float FlipAboveThresholdY => GlData.DuelActive && GlData.DuelBounds.Size.Y > 0f
		? GlData.DuelBounds.Position.Y + GlData.DuelBounds.Size.Y - 12f
		: 982f;
	internal const float ArenaLeft = 424f;
	internal const float ArenaRight = 1496f;
	internal const float RealmLabelTop = -50f;

	internal static readonly Color Gold = new(1.0f, 0.87f, 0.52f);
	internal static readonly Color GoldSoft = new(1.0f, 0.92f, 0.68f);
	internal static readonly Color Ink = new(0.06f, 0.05f, 0.03f, 0.95f);
	internal static readonly Color CrownGold = new(0.95f, 0.79f, 0.40f);
	internal static readonly Color BladeRed = new(1.0f, 0.42f, 0.40f);
	internal static readonly Color Jade = new(0.44f, 0.92f, 0.80f);
	internal static readonly Color JadeLight = new(0.82f, 1.0f, 0.95f);
	internal static readonly Color Connector = new(0.95f, 0.82f, 0.50f, 0.42f);

	internal const float SealHalfWidth = 13.0f;
	internal const float CrownHalfWidth = 14.5f;
	internal const float BladesHalfWidth = 11.0f;
	internal const float GemHalfWidth = 10.5f;

	public enum IconKind { Seal, Crown, Blades, Gem }

	public static bool IsAbove(float globalY) => globalY > FlipAboveThresholdY;

	public static float PlateTopFor(bool above) => above
		? RealmLabelTop - PlateGapFromLabel - PlateHeight
		: BelowBottom - PlateHeight;

	public static float PlateBottomFor(bool above) => PlateTopFor(above) + PlateHeight;

	/// <summary>计算牌匾为了让开左右侧栏所需施加的水平偏移量。</summary>
	public static float ComputeCenterOffset(float globalX, float halfWidth) {
		float arenaLeft = GlData.DuelActive && GlData.DuelBounds.Size.X > 0f ? GlData.DuelBounds.Position.X + 6f : ArenaLeft;
		float arenaRight = GlData.DuelActive && GlData.DuelBounds.Size.X > 0f ? GlData.DuelBounds.Position.X + GlData.DuelBounds.Size.X - 6f : ArenaRight;
		float minGlobal = arenaLeft + halfWidth + 4f;
		float maxGlobal = arenaRight - halfWidth - 4f;
		if (minGlobal > maxGlobal) return 0f;
		if (globalX < minGlobal) return minGlobal - globalX;
		if (globalX > maxGlobal) return maxGlobal - globalX;
		return 0f;
	}

	public static float HalfWidth(IconKind kind) => kind switch {
		IconKind.Seal => SealHalfWidth,
		IconKind.Crown => CrownHalfWidth,
		IconKind.Blades => BladesHalfWidth,
		IconKind.Gem => GemHalfWidth,
		_ => 0f
	};

	public static int CollectIcons(bool pathfinder, int leaderMask, Span<IconKind> icons) {
		int count = 0;
		if (pathfinder) icons[count++] = IconKind.Seal;
		if ((leaderMask & RealmLeaderBit) != 0) icons[count++] = IconKind.Crown;
		if ((leaderMask & KillLeaderBit) != 0) icons[count++] = IconKind.Blades;
		if ((leaderMask & AptitudeLeaderBit) != 0) icons[count++] = IconKind.Gem;
		return count;
	}

	public static float ContentWidth(ReadOnlySpan<IconKind> icons) {
		float contentWidth = 0f;
		for (int i = 0; i < icons.Length; i++) contentWidth += HalfWidth(icons[i]) * 2f;
		contentWidth += IconGap * (icons.Length - 1);
		return contentWidth;
	}
}
