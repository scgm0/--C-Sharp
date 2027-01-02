namespace 球武道.scripts;

/// <summary>杀戮榜：击杀数 ≥ 1 的武者参与排名，按击杀数降序 → 总修为 → 境界规则排序。</summary>
public partial class 杀戮榜 : 排行榜 {
	protected override bool Qualifies(Ball ball) => ball.击杀数 >= 1;

	protected override int CompareBalls(Ball a, Ball b) => 排行榜比较.CompareKill(a, b);

	protected override string FormatValue(Ball ball) => $"{ball.击杀数}";

	public override void _Ready() => _ReadyBind();
}
