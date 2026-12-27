using System.Linq;
using Godot;
using Godot.Collections;

namespace 球武道.scripts;

/// <summary>
/// 资质榜组件
/// </summary>
public partial class 资质榜 : VBoxContainer {
	private Array<Label> _labels;

	/// <summary>
	/// 初始化
	/// </summary>
	public override void _Ready() {
		_labels = new() {
			GetNode<Label>("Label1"),
			GetNode<Label>("Label2"),
			GetNode<Label>("Label3"),
			GetNode<Label>("Label4"),
			GetNode<Label>("Label5"),
			GetNode<Label>("Label6"),
			GetNode<Label>("Label7"),
			GetNode<Label>("Label8"),
			GetNode<Label>("Label9"),
			GetNode<Label>("Label10")
		};
	}

	/// <summary>
	/// 更新
	/// </summary>
	public void 更新() {
		// 获取武者节点
		var arr = GetTree().GetNodesInGroup("武者");
		if (!arr.Any()) {
			return;
		}

		// 将武者节点按资质降序排序
		var balls = new Array<Node>(arr.OrderByDescending(a => ((Ball)a).资质).ThenByDescending(a => ((Ball)a).总修为));
		// 将排序后的节点调整大小
		balls.Resize(10);
		// 遍历每一个节点
		for (var i = 0; i < 10; i++) {
			// 获取当前节点
			var label = _labels[i];
			// 获取当前节点的子节点
			var ball = (Ball)balls[i];
			// 设置文本颜色
			label.Modulate = Colors.Black;
			if (ball == null || ball.已死) {
				continue;
			}

			// 设置文本颜色
			label.Modulate = ball.Body.Modulate;
			// 设置文本
			label.Text = $"{ball.名字}：{ball.资质:F1}";
		}
	}
}