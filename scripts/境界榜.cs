using System;
using System.Collections.Generic;
using Godot;

namespace 球武道.scripts;

public partial class 境界榜 : VBoxContainer {
	private Label[] _labels = [];
	private readonly Ball[] _top = new Ball[10];

	public Ball 榜首 {
		get {
			var top = _top[0];
			return top is not null && top.IsAlive && !top.禁忌 ? top : null;
		}
	}
	private readonly List<Ball> _activeScratch = new(256);
	private readonly string[] _lastTexts = new string[10];
	private readonly Color[] _lastColors = new Color[10];

	public override void _Ready() {
		_labels = [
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
		];
	}

	public void 更新() {
		var active = _activeScratch;
		BallWorld.CopyActiveBallsTo(active);
		int activeCount = active.Count;
		if (activeCount == 0) {
			// 活跃武者清空时清掉旧榜单，否则残留的旧对象会被当作榜首。
			for (int i = 0; i < 10; i++) {
				_top[i] = null;
				var label = _labels[i];
				if (_lastColors[i] != Colors.Black) {
					label.Modulate = Colors.Black;
					_lastColors[i] = Colors.Black;
				}
			}
			return;
		}
		int count = 0;
		for (int i = 0; i < activeCount; i++) {
			var ball = active[i];
			if (ball is null || !ball.IsAlive || ball.禁忌) continue;
			int lo = 0, hi = count;
			while (lo < hi) {
				int mid = (lo + hi) >> 1;
				if (CompareBalls(ball, _top[mid]) < 0) hi = mid;
				else lo = mid + 1;
			}
			if (lo >= 10) continue;
			int limit = count < 10 ? count : 9;
			for (int j = limit; j > lo; j--) _top[j] = _top[j - 1];
			_top[lo] = ball;
			if (count < 10) count++;
		}

		for (int i = 0; i < 10; i++) {
			var label = _labels[i];
			if (i >= count || _top[i] is null || !_top[i].IsAlive) {
				if (_lastColors[i] != Colors.Black) {
					label.Modulate = Colors.Black;
					_lastColors[i] = Colors.Black;
				}
				continue;
			}

			var candidate = _top[i];
			var color = candidate.BodyColor;
			if (_lastColors[i] != color) {
				label.Modulate = color;
				_lastColors[i] = color;
			}

			string text = $"{candidate.名字}：{candidate.RealmName}";
			if (_lastTexts[i] != text) {
				label.Text = text;
				_lastTexts[i] = text;
			}
		}
	}

	private static int CompareBalls(Ball a, Ball b) {
		int realm = ((int)b.境界).CompareTo((int)a.境界);
		if (realm != 0) return realm;
		double ratioA = a.修为上限 > 0 ? a.修为 / a.修为上限 : 0.0;
		double ratioB = b.修为上限 > 0 ? b.修为 / b.修为上限 : 0.0;
		return ratioB.CompareTo(ratioA);
	}
}
