using System;
using System.Collections.Generic;
using Godot;

namespace 球武道.scripts;

/// <summary>
/// 三榜（境界/杀戮/资质）共用的 Top10 排行榜逻辑：统一剔除禁忌与死亡球、统一并列判定、
/// 稳定排序与 Label 增量刷新。子类只需提供比较器、格式化文本与（可选的）入榜条件。
/// </summary>
public abstract partial class 排行榜 : VBoxContainer {
	public const int TopLimit = 10;

	private Label[] _labels = [];
	private readonly Ball[] _top = new Ball[TopLimit];
	private readonly Ball[] _prevTop = new Ball[TopLimit];
	private readonly List<Ball> _activeScratch = new(256);
	private readonly string[] _lastTexts = new string[TopLimit];
	private readonly Color[] _lastColors = new Color[TopLimit];

	/// <summary>榜首（第一名）仍在场时返回；并列第一的其余成员见 HasLeaderBadge。</summary>
	public Ball 榜首 {
		get {
			var top = _top[0];
			return top is not null && top.IsAlive && !top.禁忌 ? top : null;
		}
	}

	/// <summary>该球是否属于某项榜单的榜首（含并列第一）。用于身份牌与并列标识。</summary>
	public bool IsLeader(Ball ball) {
		if (ball is null || !ball.IsAlive || ball.禁忌) return false;
		if (ReferenceEquals(_top[0], ball)) return true;
		for (int i = 1; i < TopLimit; i++) {
			if (ReferenceEquals(_top[i], ball)) return CompareBalls(_top[0], ball) == 0;
		}
		return false;
	}

	protected abstract int CompareBalls(Ball a, Ball b);
	protected abstract string FormatValue(Ball ball);
	protected virtual bool Qualifies(Ball ball) => true;

	protected virtual void _ReadyBind() {
		_labels = new Label[TopLimit];
		for (int i = 0; i < TopLimit; i++) {
			var label = GetNodeOrNull<Label>($"Label{i + 1}");
			if (label is not null) {
				// 右栏三列每列仅约 124px，长境界名会溢出；统一裁剪并超长省略。
				label.ClipText = true;
				label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
			}
			_labels[i] = label;
		}
	}

	/// <summary>用当前活跃球花名册重算榜单并增量刷新 Label。</summary>
	public bool 更新() {
		var active = _activeScratch;
		BallWorld.CopyActiveBallsTo(active);
		return 更新(active);
	}

	/// <summary>用给定活跃球名单重算榜单并增量刷新 Label。返回榜单（名次、成员或文本）是否发生变化。</summary>
	public bool 更新(IReadOnlyList<Ball> active) {
		for (int i = 0; i < TopLimit; i++) {
			_prevTop[i] = _top[i];
			_top[i] = null;
		}

		int count = 0;
		int activeCount = active.Count;
		for (int i = 0; i < activeCount; i++) {
			var ball = active[i];
			if (ball is null || !ball.IsAlive || ball.禁忌 || !Qualifies(ball)) continue;
			int lo = 0, hi = count;
			while (lo < hi) {
				int mid = (lo + hi) >> 1;
				if (CompareBalls(ball, _top[mid]) < 0) hi = mid;
				else lo = mid + 1;
			}
			if (lo >= TopLimit) continue;
			int limit = count < TopLimit ? count : TopLimit - 1;
			for (int j = limit; j > lo; j--) _top[j] = _top[j - 1];
			_top[lo] = ball;
			if (count < TopLimit) count++;
		}

		bool changed = false;
		for (int i = 0; i < TopLimit; i++) {
			if (!ReferenceEquals(_prevTop[i], _top[i])) changed = true;
			var label = _labels[i];
			if (label is null) continue;
			if (i >= count) {
				if (_lastTexts[i] != "") {
					label.Text = "";
					_lastTexts[i] = "";
					changed = true;
				}
				if (_lastColors[i] != Colors.Black) {
					label.Modulate = Colors.Black;
					_lastColors[i] = Colors.Black;
				}
				continue;
			}

			var candidate = _top[i];
			string text = $"{candidate.名字}：{FormatValue(candidate)}";
			if (_lastTexts[i] != text) {
				label.Text = text;
				_lastTexts[i] = text;
				changed = true;
			}
			var color = candidate.BodyColor;
			if (_lastColors[i] != color) {
				label.Modulate = color;
				_lastColors[i] = color;
			}
		}
		return changed;
	}
}

/// <summary>排行榜比较器（返回负数者优先）。</summary>
internal static class 排行榜比较 {
	public static int CompareRealm(Ball a, Ball b) {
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

	public static int CompareKill(Ball a, Ball b) {
		int c = b.击杀数.CompareTo(a.击杀数);
		if (c != 0) return c;
		// 并列（击杀数与总修为都相同）时返回 0，让并列第一共享榜首徽章。
		return b.总修为.CompareTo(a.总修为);
	}

	public static int CompareAptitude(Ball a, Ball b) {
		int c = b.资质.CompareTo(a.资质);
		if (c != 0) return c;
		// 并列（资质与总修为都相同）时返回 0，让并列第一共享榜首徽章。
		return b.总修为.CompareTo(a.总修为);
	}
}
