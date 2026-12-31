using System;
using System.Collections.Generic;
using Godot;

namespace 球武道.scripts;

public enum AnnouncementKind {
	Breakthrough,
	Death,
	RuinBorn,
	RuinDestroyed,
	RuinAvatar,
	TabooDeath,
	FounderDeath,
	Other
}

public enum AnnouncementRole {
	Subject,
	Victim,
	Killer,
	Ruin
}

public readonly record struct AnnouncementKey(ulong InstanceId, int Generation);

/// <summary>公告对象在发布时的不可变快照；Generation 用于区分同一实例的不同世代（球出生为 1，禁地成长递增）。</summary>
public sealed class AnnouncementSubjectSnapshot {
	public ulong InstanceId;
	public int Generation;
	public string Name = "";
	public string RealmName = "";
	public Color FactionColor;
	public AnnouncementRole Role;
	public Vector2 SnapshotPosition;
	public bool IsBuilding;
	/// <summary>禁地的成长世代（每次成长递增）。球沿用 Generation；供 Registry 判定同一实例是否仍是同一“主体”。</summary>
	public int EntityGeneration;

	public AnnouncementKey Key => new(InstanceId, Generation);
}

public sealed class AnnouncementSegment {
	public int Year;
	public int Month;
	public string RawText = "";

	public string Render(int highlightSize) {
		return $"{Year}年{Month}月：{RawText.Replace("[font_size=21]", $"[font_size={highlightSize}]")}";
	}
}

/// <summary>一条结构化公告：可包含同一主题的多个片段与多个对象。</summary>
public sealed class AnnouncementData {
	public AnnouncementKind Kind;
	public readonly List<AnnouncementSubjectSnapshot> Subjects = new(4);
	public readonly List<AnnouncementSegment> Segments = new(2);
	public string PendingText;

	public AnnouncementKey PrimaryKey => Subjects.Count > 0 ? Subjects[0].Key : default;
	public bool HasPrimaryKey => Subjects.Count > 0 && Subjects[0].InstanceId != 0;

	public void AddSubject(AnnouncementSubjectSnapshot subject) {
		if (subject is null || subject.InstanceId == 0) return;
		for (int i = 0; i < Subjects.Count; i++) {
			if (Subjects[i].Key == subject.Key) {
				Subjects[i].Role = subject.Role;
				Subjects[i].Name = subject.Name;
				Subjects[i].RealmName = subject.RealmName;
				Subjects[i].FactionColor = subject.FactionColor;
				Subjects[i].SnapshotPosition = subject.SnapshotPosition;
				return;
			}
		}
		Subjects.Add(subject);
	}

	public void Stamp(int year, int month) {
		if (PendingText is null) return;
		Segments.Add(new AnnouncementSegment { Year = year, Month = month, RawText = PendingText });
		PendingText = null;
	}

	public void MergeFrom(AnnouncementData other) {
		for (int i = 0; i < other.Segments.Count; i++) {
			Segments.Add(other.Segments[i]);
		}
		for (int i = 0; i < other.Subjects.Count; i++) {
			AddSubject(other.Subjects[i]);
		}
	}

	public string RenderText() {
		int highlightSize = Segments.Count <= 1 ? 26 : (Segments.Count == 2 ? 22 : 19);
		if (Segments.Count == 0) return "";
		if (Segments.Count == 1) return Segments[0].Render(highlightSize);
		var parts = new string[Segments.Count];
		for (int i = 0; i < parts.Length; i++) {
			parts[i] = Segments[i].Render(highlightSize);
		}
		return string.Join("\n", parts);
	}
}

/// <summary>记录死亡/消失对象的最后位置，供公告显示时生成墓碑标记；重置整局时清空。</summary>
public static class AnnouncementRegistry {
	private sealed class TargetState {
		public Vector2 LastPosition;
		public bool HasPosition;
		public bool Dead;
		public bool Gone;
	}

	private static readonly Dictionary<AnnouncementKey, TargetState> States = new(32);
	// 上限保护：极长局中对象/世代不断累积时，超过阈值后清掉已死亡/消失的旧记录，避免无界增长。
	private const int MaxStates = 2048;

	private static TargetState GetOrCreate(AnnouncementKey key, Vector2 position) {
		if (!States.TryGetValue(key, out var state)) {
			state = new TargetState();
			States[key] = state;
		}
		if (!state.HasPosition) {
			state.LastPosition = position;
			state.HasPosition = true;
		}
		return state;
	}

	private static void PruneIfNeeded() {
		if (States.Count <= MaxStates) return;
		var stale = new System.Collections.Generic.List<AnnouncementKey>();
		foreach (var pair in States) {
			if (pair.Value.Dead || pair.Value.Gone) stale.Add(pair.Key);
		}
		for (int i = 0; i < stale.Count; i++) States.Remove(stale[i]);
	}

	public static void MarkDead(ulong instanceId, int generation, Vector2 position) {
		var state = GetOrCreate(new AnnouncementKey(instanceId, generation), position);
		state.Dead = true;
		state.LastPosition = position;
		state.HasPosition = true;
		PruneIfNeeded();
	}

	public static void MarkGone(ulong instanceId, int generation, Vector2 position) {
		var state = GetOrCreate(new AnnouncementKey(instanceId, generation), position);
		state.Dead = true;
		state.Gone = true;
		state.LastPosition = position;
		state.HasPosition = true;
		PruneIfNeeded();
	}

	public static void Touch(AnnouncementSubjectSnapshot snapshot) {
		if (snapshot is null || snapshot.InstanceId == 0) return;
		GetOrCreate(snapshot.Key, snapshot.SnapshotPosition);
	}

	/// <summary>
	/// 过滤伪造/损坏的 InstanceId：Godot ObjectID 的低 24 位为 ObjectDB 槽位，槽位必须非 0 且小于 2^24；
	/// 若把槽位越界的 id 传给 InstanceFromId，引擎会报 “Condition "slot >= slot_max" is true” 错误。
	/// </summary>
	public static bool IsPlausibleInstanceId(ulong instanceId) {
		ulong slot = instanceId & 0xFFFFFFul;
		return instanceId != 0 && slot != 0;
	}

	/// <summary>显示时解析对象：存活则返回实时节点，否则返回最后记录的位置用于墓碑标记。</summary>
	public static bool Resolve(AnnouncementSubjectSnapshot snapshot, out Node2D liveNode, out Vector2 position, out bool alive) {
		liveNode = null;
		position = default;
		alive = false;
		if (snapshot is null || snapshot.InstanceId == 0) return false;
		position = snapshot.SnapshotPosition;

		if (!IsPlausibleInstanceId(snapshot.InstanceId) || snapshot.Generation <= 0) return true;
		// 禁地/传承：发布时仍在场即视为存活；只有禁地被领取、覆灭、化形释放时 DisableAndFree() 才会 MarkGone，
		// 届时状态表才转为墓碑样式（已消失）。原实现无条件只 return true 而 alive 保持 false，
		// 导致「禁地出世」等公告把存活状态误显示为「已消失」。
		if (snapshot.IsBuilding) {
			if (States.TryGetValue(snapshot.Key, out var buildingState) && buildingState.HasPosition) {
				position = buildingState.LastPosition;
				if (buildingState.Dead || buildingState.Gone) return true;
			}
			// 实例在树且未排队销毁 → 实时跟随（成长中同一个 Area2D 持续更新位置/颜色）；
			// 已经释放但尚未收到 MarkGone 的极端情况仍视为存活，不误报「已消失」。
			if (GodotObject.InstanceFromId(snapshot.InstanceId) is Node2D building &&
				GodotObject.IsInstanceValid(building) && building.IsInsideTree() && !building.IsQueuedForDeletion()) {
				liveNode = building;
				position = building.GlobalPosition;
			}
			alive = true;
			return true;
		}

		if (States.TryGetValue(snapshot.Key, out var state) && state.HasPosition) {
			position = state.LastPosition;
			if (state.Dead || state.Gone) return true;
		}

		if (GodotObject.InstanceFromId(snapshot.InstanceId) is Ball ball &&
			GodotObject.IsInstanceValid(ball) && ball.IsInsideTree() && !ball.IsQueuedForDeletion() &&
			ball.Generation == snapshot.Generation && !ball.已死) {
			liveNode = ball;
			position = ball.GlobalPosition;
			alive = true;
			return true;
		}
		return true;
	}

	public static void Clear() {
		States.Clear();
	}
}

/// <summary>世界空间的公告标记层，独立于 Ball 节点，彼此死亡/入池/释放不影响标记。</summary>
public partial class AnnouncementMarkerLayer : Node2D {
	private readonly List<AnnouncementMarker> _active = new(4);

	public override void _Process(double delta) {
		if (_active.Count > 1) LayoutLabels();
	}

	private void LayoutLabels() {
		for (int i = 0; i < _active.Count; i++) {
			var current = _active[i];
			int row = 0;
			for (int j = 0; j < i; j++) {
				var other = _active[j];
				if (current.GlobalPosition.DistanceSquaredTo(other.GlobalPosition) < 4900f && other.LabelRow >= row) {
					row = other.LabelRow + 1;
				}
			}
			current.SetLabelRow(row);
		}
	}

	public void Show(IReadOnlyList<AnnouncementSubjectSnapshot> subjects) {
		Clear();
		if (subjects is null) return;
		for (int i = 0; i < subjects.Count; i++) {
			var snapshot = subjects[i];
			if (snapshot is null || snapshot.InstanceId == 0) continue;
			// 公告频次很低，直接创建/释放标记，不用对象池，避免复用节点的位置残影。
			var marker = new AnnouncementMarker {
				PhysicsInterpolationMode = PhysicsInterpolationModeEnum.Off
			};
			AddChild(marker);
			marker.Begin(snapshot);
			_active.Add(marker);
		}
		LayoutLabels();
	}

	public void Clear() {
		for (int i = 0; i < _active.Count; i++) {
			var marker = _active[i];
			if (GodotObject.IsInstanceValid(marker)) {
				marker.End();
				marker.QueueFree();
			}
		}
		_active.Clear();
	}
}

/// <summary>单个公告对象标记：中性金色环+箭头+姓名牌；死亡/消失变为墓碑样式，禁地使用方框。</summary>
public partial class AnnouncementMarker : Node2D {
	private static readonly Color ActiveGold = new(1.0f, 0.88f, 0.48f);
	private static readonly Color DeadGray = new(0.86f, 0.90f, 0.97f);

	private AnnouncementSubjectSnapshot _snapshot;
	private Node2D _liveNode;
	private Label _label;
	private bool _alive;
	private bool _lastAlive;
	private string _lastLabel = "";
	private float _time;
	private bool _labelOnLeft;
	public int LabelRow { get; private set; }

	public void SetLabelRow(int row) {
		if (row == LabelRow) return;
		LabelRow = row;
		ApplyLabelPosition();
	}

	public void Begin(AnnouncementSubjectSnapshot snapshot) {
		_snapshot = snapshot;
		_time = 0f;
		_lastLabel = "";
		EnsureLabel();
		SetLabelRow(0);
		UpdateResolution();
		_labelOnLeft = GlobalPosition.X > 1180f;
		ApplyLabelPosition();
		_lastAlive = !_alive;
		UpdateLabel();
		SetProcess(true);
		Visible = true;
		ResetPhysicsInterpolation();
		QueueRedraw();
	}

	public void End() {
		_snapshot = null;
		_liveNode = null;
		SetProcess(false);
		Visible = false;
	}

	private void EnsureLabel() {
		if (_label is not null) return;
		_label = new Label {
			Name = "NameLabel",
			Size = new Vector2(230f, 32f),
			HorizontalAlignment = HorizontalAlignment.Left,
			VerticalAlignment = VerticalAlignment.Center,
			MouseFilter = Control.MouseFilterEnum.Ignore,
			ZIndex = 1
		};
		_label.AddThemeColorOverride("font_color", new Color(1.0f, 0.93f, 0.72f));
		_label.AddThemeColorOverride("font_outline_color", new Color(0.02f, 0.03f, 0.05f, 0.95f));
		_label.AddThemeConstantOverride("outline_size", 6);
		_label.AddThemeFontSizeOverride("font_size", 22);
		AddChild(_label);
	}

	private void ApplyLabelPosition() {
		if (_label is null) return;
		_label.HorizontalAlignment = _labelOnLeft ? HorizontalAlignment.Right : HorizontalAlignment.Left;
		float x = _labelOnLeft ? -322f : 92f;
		_label.Position = new Vector2(x, -16f + LabelRow * 34f);
	}

	private void UpdateLabelSide() {
		bool left = GlobalPosition.X > 1180f;
		if (left == _labelOnLeft) return;
		_labelOnLeft = left;
		ApplyLabelPosition();
	}

	private void UpdateResolution() {
		if (_snapshot is null) return;
		AnnouncementRegistry.Resolve(_snapshot, out _liveNode, out Vector2 position, out _alive);
		GlobalPosition = _liveNode is not null ? _liveNode.GlobalPosition : position;
	}

	private void UpdateLabel() {
		if (_snapshot is null || _label is null) return;
		string buildingTag = _snapshot.IsBuilding && _snapshot.RealmName == "传承" ? "传承" : "禁地";
		string text = _snapshot.IsBuilding ? $"{buildingTag} · {_snapshot.Name}" : $"{_snapshot.Name} · {_snapshot.RealmName}";
		if (!_alive) {
			text += _snapshot.IsBuilding ? " · 已消失" : " · 已陨落";
		}
		if (text != _lastLabel) {
			_lastLabel = text;
			_label.Text = text;
		}
		if (_alive != _lastAlive) {
			_lastAlive = _alive;
			_label.AddThemeColorOverride("font_color", _alive ? new Color(1.0f, 0.93f, 0.72f) : new Color(0.80f, 0.84f, 0.90f));
			_label.Modulate = _alive ? Colors.White : new Color(0.86f, 0.88f, 0.92f, 0.86f);
		}
	}

	public override void _Process(double delta) {
		if (_snapshot is null) return;
		_time += (float)delta;
		UpdateResolution();
		UpdateLabelSide();
		UpdateLabel();
		QueueRedraw();
	}

	public override void _Draw() {
		if (_snapshot is null) return;
		float pulse = 0.5f + 0.5f * Mathf.Sin(_time * 5.0f);
		Color glowColor = _alive
			? new Color(ActiveGold.R, ActiveGold.G, ActiveGold.B, 0.84f + 0.16f * pulse)
			: new Color(DeadGray.R, DeadGray.G, DeadGray.B, 0.70f + 0.22f * pulse);
		Color boldColor = _alive
			? new Color(1.0f, 0.95f, 0.72f, 0.96f)
			: new Color(0.97f, 0.98f, 1.0f, 0.94f);

		// 亮框的统一画法：先铺一层半透明同色光晕（宽描边），再叠清晰粗主线与高光细线，亮度明显高于旧版。
		if (_snapshot.IsBuilding) {
			float r = 43f + pulse * 2.5f;
			float len = 13f;
			var corners = new[] {
				(new Vector2(-r, -r), new Vector2(1f, 0f), new Vector2(0f, 1f)),
				(new Vector2(r, -r), new Vector2(-1f, 0f), new Vector2(0f, 1f)),
				(new Vector2(-r, r), new Vector2(1f, 0f), new Vector2(0f, -1f)),
				(new Vector2(r, r), new Vector2(-1f, 0f), new Vector2(0f, -1f))
			};
			for (int i = 0; i < corners.Length; i++) {
				var corner = corners[i];
				Vector2 a = corner.Item1;
				Vector2 hEnd = a + corner.Item2 * len;
				Vector2 vEnd = a + corner.Item3 * len;
				DrawLine(a, hEnd, new Color(glowColor.R, glowColor.G, glowColor.B, glowColor.A * 0.42f), 10f, true);
				DrawLine(a, vEnd, new Color(glowColor.R, glowColor.G, glowColor.B, glowColor.A * 0.42f), 10f, true);
				DrawLine(a, hEnd, boldColor, 4.6f, true);
				DrawLine(a, vEnd, boldColor, 4.6f, true);
			}
			if (!_alive) {
				Color xGlow = new(glowColor.R, glowColor.G, glowColor.B, glowColor.A * 0.42f);
				DrawLine(new Vector2(-14f, -14f), new Vector2(14f, 14f), xGlow, 10f, true);
				DrawLine(new Vector2(-14f, 14f), new Vector2(14f, -14f), xGlow, 10f, true);
				DrawLine(new Vector2(-14f, -14f), new Vector2(14f, 14f), boldColor, 4.6f, true);
				DrawLine(new Vector2(-14f, 14f), new Vector2(14f, -14f), boldColor, 4.6f, true);
			}
			return;
		}

		float radius = 33f + pulse * 2.5f;
		Color halo = new(glowColor.R, glowColor.G, glowColor.B, glowColor.A * 0.38f);
		DrawArc(Vector2.Zero, radius, 0f, Mathf.Tau, 56, halo, 10f, true);
		DrawArc(Vector2.Zero, radius, 0f, Mathf.Tau, 56, boldColor, 4.6f, true);
		DrawArc(Vector2.Zero, radius - 7f, 0f, Mathf.Tau, 44, new Color(glowColor.R, glowColor.G, glowColor.B, glowColor.A * 0.60f), 2.6f, true);
		var arrow = new[] {
			new Vector2(0f, -51f),
			new Vector2(-11f, -67f),
			new Vector2(11f, -67f)
		};
		DrawColoredPolygon(arrow, halo);
		var arrowBold = new[] {
			new Vector2(0f, -52f),
			new Vector2(-8.5f, -65f),
			new Vector2(8.5f, -65f)
		};
		DrawColoredPolygon(arrowBold, boldColor);
		if (!_alive) {
			Color xGlow = new(glowColor.R, glowColor.G, glowColor.B, glowColor.A * 0.42f);
			DrawLine(new Vector2(-15f, -15f), new Vector2(15f, 15f), xGlow, 10f, true);
			DrawLine(new Vector2(-15f, 15f), new Vector2(15f, -15f), xGlow, 10f, true);
			DrawLine(new Vector2(-15f, -15f), new Vector2(15f, 15f), boldColor, 4.6f, true);
			DrawLine(new Vector2(-15f, 15f), new Vector2(15f, -15f), boldColor, 4.6f, true);
		}
	}
}
