namespace 球武道.scripts;

/// <summary>资质榜：按资质降序 → 总修为 → 境界规则排序的前十名。</summary>
public partial class 资质榜 : 排行榜 {
	protected override int CompareBalls(Ball a, Ball b) => 排行榜比较.CompareAptitude(a, b);

	protected override string FormatValue(Ball ball) => ball.资质.ToString("F1");

	public override void _Ready() => _ReadyBind();
}
