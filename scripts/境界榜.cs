namespace 球武道.scripts;

/// <summary>境界榜：按境界降序 → 修为进度 → 累计修为 → 当前修为排序，仅显示未陨落、非禁忌的前十名。</summary>
public partial class 境界榜 : 排行榜 {
	protected override int CompareBalls(Ball a, Ball b) => 排行榜比较.CompareRealm(a, b);

	protected override string FormatValue(Ball ball) => ball.RealmName;

	public override void _Ready() => _ReadyBind();
}
