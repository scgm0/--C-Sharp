using System;
using System.Collections.Generic;
using Godot;

namespace 球武道.scripts;

public static class 设定 {
	public enum 属性名 {
		寿命,
		年龄,
		生命上限,
		生命,
		修为上限,
		修为,
		资质,
		攻击
	}

	public struct 属性值 {
		public double? 寿命;
		public double? 年龄;
		public double? 生命上限;
		public double? 生命;
		public double? 修为上限;
		public double? 修为;
		public double? 资质;
		public double? 攻击;
	}

	public enum 境界 {
		武徒,

		炼精化气,
		炼气化神,
		炼神还虚,

		铜皮铁骨,
		毫发不爽,
		心领神会,

		滴血重生,
		合道同归,
		独步乾坤,

		武圣
	}

	public const string 禁忌阵营 = "无";
	public const string 禁忌境界名 = "禁忌";

	public static readonly Dictionary<string, Color> 阵营 = new() {
		{ "红", new(0xff5a5fff) },
		{ "黄", new(0xffd166ff) },
		{ "蓝", new(0x4cc9f0ff) },
		{ "绿", new(0x58e07bff) },
		// 禁地孕育的禁忌之球归入独立的中性灰色阵营「无」，与所有阵营（包括其他无）互为敌人。
		{ 禁忌阵营, new(0xb2b6beff) }
	};

	public static readonly Dictionary<境界, 属性值> 属性 = new(12) {
		{ 境界.武徒, new() { 寿命 = 1.0, 生命上限 = 1.0, 修为上限 = 2.0, 攻击 = 1.0 } },
		{ 境界.炼精化气, new() { 寿命 = 1.2, 生命上限 = 1.5, 生命 = 1.5, 修为上限 = 2.0, 攻击 = 1.1 } },
		{ 境界.炼气化神, new() { 寿命 = 1.2, 生命上限 = 1.5, 生命 = 1.5, 修为上限 = 2.0, 攻击 = 1.1 } },
		{ 境界.炼神还虚, new() { 寿命 = 1.2, 生命上限 = 1.5, 生命 = 1.5, 修为上限 = 3.5, 攻击 = 1.1 } },
		{ 境界.铜皮铁骨, new() { 寿命 = 1.5, 生命上限 = 2.0, 生命 = 2.0, 修为上限 = 3.5, 攻击 = 1.3 } },
		{ 境界.毫发不爽, new() { 寿命 = 1.5, 生命上限 = 2.0, 生命 = 2.0, 修为上限 = 3.5, 攻击 = 1.3 } },
		{ 境界.心领神会, new() { 寿命 = 1.5, 生命上限 = 2.0, 生命 = 2.0, 修为上限 = 5.0, 攻击 = 1.3 } },
		{ 境界.滴血重生, new() { 寿命 = 1.9, 生命上限 = 2.5, 生命 = 2.5, 修为上限 = 5.0, 攻击 = 1.6 } },
		{ 境界.合道同归, new() { 寿命 = 1.9, 生命上限 = 2.5, 生命 = 2.5, 修为上限 = 5.0, 攻击 = 1.6 } },
		{ 境界.独步乾坤, new() { 寿命 = 1.9, 生命上限 = 2.5, 生命 = 2.5, 修为上限 = 7.0, 攻击 = 1.6 } },
		{ 境界.武圣, new() { 寿命 = 5, 生命上限 = 5.0, 生命 = 5.0, 修为上限 = 10.0, 攻击 = 2.5 } }
	};
}

public partial class GlData : Node {
	[Signal]
	public delegate void LogEventHandler(string text, bool announcement = false);

	/// <summary>结构化公告事件：包含对象快照，供公告队列与场上标记使用。</summary>
	public event Action<AnnouncementData> Announcement;

	private PackedScene _ball;
	private PackedScene _particles;
	private PackedScene _tip;
	private PackedScene _inherited;
	private PackedScene _ruin;
	private PackedScene _opportunity;

	public static PackedScene Ball {
		get => Instance._ball;
	}

	public static PackedScene Particles {
		get => Instance._particles;
	}

	public static PackedScene Tip {
		get => Instance._tip;
	}

	public static PackedScene Opportunity {
		get => Instance._opportunity;
	}

	public static PackedScene Inherited {
		get => Instance._inherited;
	}

	public static PackedScene Ruin {
		get => Instance._ruin;
	}

	/// <summary>当前存活的武者，按出生顺序排列（用于高频遍历与榜单排序）。</summary>
	public static List<Ball> 活跃武者 { get; } = [with(capacity: 256)];

	public static readonly Dictionary<设定.境界, bool> 境界组 = new(12);

	/// <summary>当前对局年份（0=尚未过年；供同阵营切磋/指导的年度节流使用）。</summary>
	public static int 当前年 { get; set; }

	/// <summary>决斗场进行中：禁用同阵营切磋/指导，并在决斗场内禁止生成传承。</summary>
	public static bool DuelActive { get; internal set; }
	/// <summary>决斗场当前场地边界（世界坐标），供牌匾等按场地收拢。</summary>
	public static Rect2 DuelBounds { get; internal set; }

	/// <summary>禁地覆灭时传给机缘发球区的遗泽快照：决定发球区小球（普通机缘球）的初始属性。</summary>
	public readonly struct RuinLegacySnapshot {
		public string Name { get; init; }
		public int Growth { get; init; }
		public double Aptitude { get; init; }
		public double Cultivation { get; init; }
		public double Life { get; init; }
		public double Attack { get; init; }
		public Color Color { get; init; }
	}

	/// <summary>禁地覆灭事件：闯入者存活并覆灭禁地时触发，携带覆灭前禁地的遗泽快照供机缘发球区生成初始属性。</summary>
	public static event Action<RuinLegacySnapshot> RuinCollapsed;

	/// <summary>禁忌之球陨落时传给机缘发球区的属性快照：决定特殊（百分比）机缘球的初始全属性。</summary>
	public readonly struct TabooLegacySnapshot {
		public double Aptitude { get; init; }
		public double Attack { get; init; }
		public double LifeCap { get; init; }
		public double Life { get; init; }
		public int Realm { get; init; }
		public Color Color { get; init; }
	}

	/// <summary>禁忌之球陨落事件：禁忌球死亡时触发，携带其属性快照供机缘发球区投下一颗彩色百分比机缘球。</summary>
	public static event Action<TabooLegacySnapshot> TabooDied;

	public static GlData Instance { get; private set; }

	public override void _Notification(int what) {
		if (what != NotificationEnterTree) return;
		Instance = this;
	}

	public override void _Ready() {
		// ProcessMode=Always（3）已写入 scenes/GlData.tscn 根节点。
		_ball = GD.Load<PackedScene>("res://scenes/ball.tscn");
		_particles = GD.Load<PackedScene>("res://scenes/particles.tscn");
		_tip = GD.Load<PackedScene>("res://scenes/tip.tscn");
		_inherited = GD.Load<PackedScene>("res://scenes/传承.tscn");
		_ruin = GD.Load<PackedScene>("res://scenes/禁地.tscn");
		_opportunity = GD.Load<PackedScene>("res://scenes/机缘.tscn");
		if (OS.HasFeature("movie")) {
			DisplayServer.WindowSetMode(DisplayServer.WindowMode.Fullscreen);
		}
	}

	public override void _Input(InputEvent @event) {
		if (Main.SpecialTimePauseActive) {
			if (@event.IsActionPressed("ui_cancel")) {
				GetTree().Quit();
			}
			return;
		}

		if (!OS.HasFeature("movie")) {
			if (@event.IsActionPressed("重启")) {
				GetTree().Paused = false;
				GetTree().ChangeSceneToFile("res://scenes/main.tscn");
			}

			if (@event.IsActionPressed("ui_accept")) {
				GetTree().Paused = !GetTree().Paused;
			}
		}

		if (@event.IsActionPressed("ui_cancel")) {
			GetTree().Quit();
		}
	}

	/// <summary>重新开始时清空整局状态（静态字段不会随场景切换自动重置）。</summary>
	public static void ResetSession() {
		境界组.Clear();
		活跃武者.Clear();
		BallsById.Clear();
		_nextBallId = 0;
		AnnouncementRegistry.Clear();
		Main.SpecialTimePauseActive = false;
		DuelActive = false;
		DuelBounds = default;
		当前年 = 0;
		RuinCollapsed = null;
		TabooDied = null;
	}

	/// <summary>由传承在覆灭禁地时调用，把禁地遗泽快照交给机缘发球区决定小球初始属性。</summary>
	public static void NotifyRuinCollapsed(RuinLegacySnapshot legacy) {
		RuinCollapsed?.Invoke(legacy);
	}

	/// <summary>由禁忌之球在死亡时调用，通知机缘发球区投一颗彩色百分比机缘球（附带其属性快照）。</summary>
	public static void NotifyTabooDied(TabooLegacySnapshot legacy) {
		TabooDied?.Invoke(legacy);
	}

	private static readonly Dictionary<ulong, Ball> BallsById = new(256);
	private static ulong _nextBallId;

	public static void RegisterBall(Ball ball) {
		if (ball is null) return;
		if (ball.Id == 0) ball.Id = ++_nextBallId;
		BallsById[ball.Id] = ball;
		if (!活跃武者.Contains(ball)) 活跃武者.Add(ball);
	}

	public static void UnregisterBall(Ball ball) {
		if (ball is null) return;
		活跃武者.Remove(ball);
		if (ball.Id != 0 && BallsById.TryGetValue(ball.Id, out var mapped) && ReferenceEquals(mapped, ball)) {
			BallsById.Remove(ball.Id);
		}
	}

	public static bool TryGetBall(ulong id, out Ball ball) {
		return BallsById.TryGetValue(id, out ball);
	}

	public static void MainLog(string text, bool announcement = false) {
		if (announcement) {
			Announce(text, AnnouncementKind.Other);
			return;
		}
		Instance.EmitSignal(SignalName.Log, text, false);
	}

	/// <summary>发布一条结构化公告：同时写入右侧江湖纪事日志，并附带对象快照触发公告事件。</summary>
	public static void Announce(string text, AnnouncementKind kind, params AnnouncementSubjectSnapshot[] subjects) {
		var data = new AnnouncementData {
			Kind = kind,
			PendingText = text
		};
		if (subjects is not null) {
			for (int i = 0; i < subjects.Length; i++) {
				data.AddSubject(subjects[i]);
			}
		}
		Instance.EmitSignal(SignalName.Log, text, false);
		Instance.Announcement?.Invoke(data);
	}

	public static string GetGenerateRandomChineseCharacter() {
		return ((char)Random.Shared.Next(0x4E00, 0x9FA5 + 1)).ToString();
	}

	public static string GetAgeGroup(double age, double lifespan) {
		if (lifespan <= 0 || age >= lifespan) return "已死";
		if (age <= 0) return "幼年";
		double ratio = age / lifespan;
		return ratio switch {
			< 0.05 => "幼年",
			< 0.15 => "少年",
			< 0.4 => "青年",
			< 0.6 => "中年",
			< 0.8 => "老年",
			_ => "晚年"
		};
	}
}

/// <summary>可复用的稳定排序缓冲区，避免榜单与结算反复分配 LINQ/Godot 数组。</summary>
internal sealed class BallRanker {
	private Ball[] _items = new Ball[64];
	private Ball[] _temp = new Ball[64];

	public int Count { get; private set; }
	public ReadOnlySpan<Ball> Span => _items.AsSpan(0, Count);

	public void Load(List<Ball> source) {
		int count = source.Count;
		if (count > _items.Length) {
			int capacity = _items.Length;
			while (capacity < count) capacity <<= 1;
			_items = new Ball[capacity];
			_temp = new Ball[capacity];
		}
		source.CopyTo(_items);
		Count = count;
	}

	/// <summary>稳定的自底向上归并排序，保持与原 LINQ OrderBy 相同的并列次序。</summary>
	public void Sort(Comparison<Ball> comparison) {
		if (Count < 2) return;
		Ball[] src = _items;
		Ball[] dst = _temp;
		int count = Count;
		for (int width = 1; width < count; width <<= 1) {
			int step = width << 1;
			for (int left = 0; left < count; left += step) {
				int mid = Math.Min(left + width, count);
				int right = Math.Min(left + step, count);
				int i = left, j = mid, k = left;
				while (i < mid && j < right) {
					if (comparison(src[j], src[i]) < 0) {
						dst[k++] = src[j++];
					} else {
						dst[k++] = src[i++];
					}
				}
				while (i < mid) dst[k++] = src[i++];
				while (j < right) dst[k++] = src[j++];
			}
			(src, dst) = (dst, src);
		}
		if (!ReferenceEquals(src, _items)) {
			Array.Copy(src, _items, count);
		}
	}
}
