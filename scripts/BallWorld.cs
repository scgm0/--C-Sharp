using System;
using System.Collections.Generic;
using Arch.Core;
using Godot;
using RecursiveAI.OnePhysics;
using RecursiveAI.OnePhysics.Physics2D;
using Vector2D = RecursiveAI.OneMath.Vector2D;
using Vector2F = RecursiveAI.OneMath.Vector2F;

namespace 球武道.scripts;

/// <summary>
/// 静态门面：供 Ball / Main / 决斗场 / 物件脚本调用，内部转发到 <see cref="BallWorldHost"/>。
/// </summary>
public static class BallWorld {
	public static BallWorldHost Host { get; private set; }

	public static void Init(BallWorldHost host, Main main, RigidBody2D opportunityPoint, StaticBody2D gameplayRoot) {
		Host = host;
		host.Initialize(main, opportunityPoint, gameplayRoot);
	}

	public static void Shutdown() {
		Host = null;
	}

	public static void AddBall(Ball ball) => Host?.AddBall(ball);
	public static void NotifyDeath(Ball ball) => Host?.NotifyDeath(ball);
	public static void QueueDeferred(Action action) => Host?.QueueDeferred(action);
	public static void SetFxTime(float t) => Host?.SetFxTime(t);
	public static void SetDuelBounds(Rect2 bounds) => Host?.SetDuelBounds(bounds);
	public static void DestroyWorldWalls() => Host?.DestroyWorldWalls();
	public static void DestroyNonFighters(ICollection<Ball> keep) => Host?.DestroyNonFighters(keep);
	public static float GetStringWidth(string text, int fontSize) => Host?.GetStringWidth(text, fontSize) ?? text.Length * fontSize;
}

/// <summary>
/// 无节点小球世界的宿主：
///  - Arch ECS 保存每颗球实体（用于遍历/同步）；
///  - OnePhysics 世界负责碰撞与移动（无 Godot 物理节点）；
///  - RenderingServer 直接绘制（3 层 MultiMesh + 文本 RID + 徽章 RID），不发每球 CanvasItem 节点。
/// </summary>
public partial class BallWorldHost : Node2D {
	private struct BallComp {
		public Ball Ball;
	}

	private const int MaxInstances = 256;
	private const float BallRadius = 19.5f;

	private const string CircleShaderCode = """
shader_type canvas_item;
uniform float outer_radius : hint_range(0.0, 1.0) = 1.0;
uniform float inner_radius : hint_range(0.0, 1.0) = 0.75;
uniform float turn = 0.0;
uniform float blur = 0.005;
uniform float fill_ratio = 0.75;

vec2 rotate_uv(vec2 uv, vec2 pivot, float rotation) {
	float cosa = cos(rotation);
	float sina = sin(rotation);
	uv -= pivot;
	return vec2(cosa * uv.x - sina * uv.y, cosa * uv.y + sina * uv.x) + pivot;
}

float circle(vec2 uv, float value) {
	float d = length(uv);
	float t = smoothstep(inner_radius + blur, inner_radius - blur, d)
		- smoothstep(outer_radius + blur, outer_radius - blur, d);
	return t;
}

float mask(vec2 uv, float value) {
	if (value <= 0.0) return 0.0;
	if (value >= 1.0) return 1.0;
	float radius = max(length(uv), 0.0001);
	float angle_cos = -uv.y / radius;
	float threshold = cos(value * PI);
	float aa = fwidth(angle_cos) * 1.15 + 0.0005;
	return smoothstep(threshold - aa, threshold + aa, angle_cos);
}

void fragment() {
	vec2 uv = (UV * 2.0) - 1.0;
	vec2 origin = vec2(0.0);
	uv = rotate_uv(uv, origin, turn * TAU);
	float t = mask(uv, fill_ratio);
	float c = circle(uv, 0.5);
	COLOR *= vec4(t * c);
}
""";

	private const string CultivationShaderCode = """
shader_type canvas_item;
uniform float outer_radius : hint_range(0.0, 1.0) = 0.8;
uniform float inner_radius : hint_range(0.0, 1.0) = 0.95;
uniform float turn = 0.0;
uniform float blur = 0.005;

varying float v_fill;

vec2 rotate_uv(vec2 uv, vec2 pivot, float rotation) {
	float cosa = cos(rotation);
	float sina = sin(rotation);
	uv -= pivot;
	return vec2(cosa * uv.x - sina * uv.y, cosa * uv.y + sina * uv.x) + pivot;
}

float circle(vec2 uv, float value) {
	float d = length(uv);
	float t = smoothstep(inner_radius + blur, inner_radius - blur, d)
		- smoothstep(outer_radius + blur, outer_radius - blur, d);
	return t;
}

float mask(vec2 uv, float value) {
	if (value <= 0.0) return 0.0;
	if (value >= 1.0) return 1.0;
	float radius = max(length(uv), 0.0001);
	float angle_cos = -uv.y / radius;
	float threshold = cos(value * PI);
	float aa = fwidth(angle_cos) * 1.15 + 0.0005;
	return smoothstep(threshold - aa, threshold + aa, angle_cos);
}

void vertex() {
	v_fill = INSTANCE_CUSTOM.x;
}

void fragment() {
	vec2 uv = (UV * 2.0) - 1.0;
	vec2 origin = vec2(0.0);
	uv = rotate_uv(uv, origin, turn * TAU);
	float t = mask(uv, v_fill);
	float c = circle(uv, 0.5);
	COLOR *= vec4(t * c);
}
""";

	private const string GlowShaderCode = """
shader_type canvas_item;
render_mode unshaded, blend_add;

uniform float fx_time = 0.0;
uniform float base_strength = 0.46;
uniform float hit_strength = 1.4;
uniform float hit_duration = 0.24;

varying float v_hit_start;

void vertex() {
	v_hit_start = INSTANCE_CUSTOM.x;
}

void fragment() {
	vec2 uv = UV * 2.0 - 1.0;
	float d = length(uv);
	float edge_mask = 1.0 - smoothstep(0.88, 1.0, d);
	float ring_halo = exp(-pow((d - 0.50) / 0.24, 2.0)) * edge_mask;
	float outer_glow = pow(max(1.0 - d, 0.0), 2.4) * 0.45 * edge_mask;
	float core = smoothstep(0.45, 0.0, d) * 0.16 * edge_mask;
	float hit = clamp(1.0 - (fx_time - v_hit_start) / hit_duration, 0.0, 1.0);
	hit *= hit;
	float shape = ring_halo * 0.62 + outer_glow + core;
	float a = shape * (base_strength + hit * hit_strength);
	a = clamp(a, 0.0, 1.8);
	COLOR = vec4(COLOR.rgb * a, a);
}
""";

	private sealed class BallRenderCache {
		public string NameText = "";
		public string RealmText = "";
		public string AgeText = "";
		public int RealmFontSize = -1;
		public Rid NameRid, RealmRid, AgeRid;
	}
	private readonly Dictionary<Ball, BallRenderCache> _renderCache = new(256);
	private int _renderStamp;

	private sealed class RenderGroup {
		public float[] GlowBuf = null!;
		public float[] CultBuf = null!;
		public float[] BodyBuf = null!;
		public int GlowStride, CultStride, BodyStride;
		public int GlowCount, CultCount, BodyCount;
		public Rid GlowRid, CultRid, BodyRid, TextRid, BadgeRid;
		public Rid GlowMMRid, CultMMRid, BodyMMRid;
		public ShaderMaterial GlowMat = null!, CultMat = null!, BodyMat = null!;
		public MultiMesh GlowMM = null!, CultMM = null!, BodyMM = null!;
		public QuadMesh GlowQuad = null!, CultQuad = null!, BodyQuad = null!;
	}

	private Arch.Core.World _ecs = null!;
	private PhysicsWorld2D _physics = null!;
	private QueryDescription _ballQuery;
	private readonly Material2D _mat = new(0f, 1f, 0f);

	private readonly Dictionary<Body, Ball> _bodyToBall = new(256);
	private readonly Dictionary<Ball, Body> _ballBody = new(256);
	private readonly Dictionary<Ball, Entity> _ballEntity = new(256);
	private readonly Dictionary<Ball, Vector2> _syncedPos = new(256);
	private readonly Dictionary<Ball, Vector2> _syncedVel = new(256);
	private readonly List<Ball> _balls = new(256);
	private readonly List<(Ball owner, Ball other)> _contacts = new(64);
	private readonly List<(Ball ball, float remaining)> _dead = new(16);
	private readonly List<Action> _deferred = new(8);
	private readonly List<Ball> _oppContacts = new(8);
	private readonly HashSet<Ball> _oppSeen = new(16);
	private readonly List<Body> _worldWalls = new(8);
	private readonly List<Body> _duelWalls = new(8);
	private Body _oppPointBody;

	private Main _main = null!;
	private RigidBody2D _opportunityPoint = null!;
	private StaticBody2D _gameplayRoot = null!;
	private Font _font = null!;
	private Font _fallbackFont = null!;
	public Font Font => _font;

	private RenderGroup _group0 = null!, _group1 = null!;
	private CanvasLayer _showcaseCanvas = null!;
	private Node2D _showcaseRoot = null!;
	private bool _initialized;
	private const TextServer.JustificationFlag _jst = TextServer.JustificationFlag.None;
	private const TextServer.Direction _dir = TextServer.Direction.Auto;
	private const TextServer.Orientation _orient = TextServer.Orientation.Horizontal;
	private static readonly bool ProfEnabled = System.Environment.GetEnvironmentVariable("GDFF_ECSPROF") == "1";
	private static readonly bool SkipRender = System.Environment.GetEnvironmentVariable("GDFF_ECSNORENDER") == "1";
	private static readonly bool SkipText = System.Environment.GetEnvironmentVariable("GDFF_ECSNOTEXT") == "1";
	private static readonly bool SkipBadge = System.Environment.GetEnvironmentVariable("GDFF_ECSNOBADGE") == "1";
	private static readonly bool SkipMulti = System.Environment.GetEnvironmentVariable("GDFF_ECSNOMULTI") == "1";
	private static readonly bool SkipPhysics = System.Environment.GetEnvironmentVariable("GDFF_ECSNOPHYS") == "1";
	private readonly System.Diagnostics.Stopwatch _swRender = new();
	private readonly System.Diagnostics.Stopwatch _swPhys = new();
	private double _statRender, _statPhys, _statText, _statBadge, _statTotalShape, _statTotalText;
	private int _statFrames;
	private double _statTimer;

	public override void _EnterTree() {
		ProcessPriority = 100;
		// 始终运行 _Process 以便暂停期间仍能更新公告压暗；物理步进在 _PhysicsProcess 中检查 Paused。
		ProcessMode = ProcessModeEnum.Always;
	}

	public void Initialize(Main main, RigidBody2D opportunityPoint, StaticBody2D gameplayRoot) {
		_main = main;
		_opportunityPoint = opportunityPoint;
		_gameplayRoot = gameplayRoot;
		_ecs = Arch.Core.World.Create();
		_ballQuery = new QueryDescription().WithAll<BallComp>();
		_physics = new PhysicsWorld2D(new WorldOptions2D {
			LengthUnit = new LengthUnit(0.01),
			Gravity = new Vector2F(0f, 0f),
			ContinuousEnabled = true,
			SleepEnabled = false,
			// 像素世界（1 单位 = 1 cm）：默认阈值 1 m/s 经 LengthUnit 换算为 100 px/s，
			// 会吞掉初速 45 px/s 的球（及低速球-球接触）的弹性恢复冲量；显式设 0 关闭阈值。
			RestitutionThreshold = 0f,
			Events = EventMask.ContactBegin
		});
		_font = GD.Load<Font>("res://assets/SourceHanSansSC/SourceHanSansSC-Medium.ttf") ?? ThemeDB.FallbackFont;
		_fallbackFont = ThemeDB.FallbackFont;
		AddWorldWalls();
		if (opportunityPoint is not null) {
			Vector2 p = opportunityPoint.GlobalPosition;
			_oppPointBody = _physics.AddCircle(17f, new Vector2D(p.X, p.Y), BodyType.Dynamic, _mat, density: 1f);
			_oppPointBody.SetMass(1f);
			_oppPointBody.Constraints = RigidbodyConstraints.FreezeRotation;
			_oppPointBody.OnCollisionEnter += c => {
				if (_bodyToBall.TryGetValue(c.Other, out var ball)) _oppContacts.Add(ball);
			};
		}
		InitializeRendering();
		_initialized = true;
	}

	// ---------------------------------------------------------------- walls

	private void AddWorldWalls() {
		// 大世界 6 面静态墙（scenes/main.tscn StaticBody2D）。
		AddWall(_worldWalls, new Vector2F(20f, 1080f), new Vector2D(10f, 540f));
		AddWall(_worldWalls, new Vector2F(20f, 1080f), new Vector2D(1910f, 540f));
		AddWall(_worldWalls, new Vector2F(1920f, 20f), new Vector2D(960f, 10f));
		AddWall(_worldWalls, new Vector2F(1920f, 20f), new Vector2D(960f, 1070f));
		AddWall(_worldWalls, new Vector2F(20f, 1080f), new Vector2D(430f, 540f));
		AddWall(_worldWalls, new Vector2F(20f, 1080f), new Vector2D(1490f, 540f));
	}

	private void AddWall(List<Body> list, Vector2F size, Vector2D at) {
		Body b = _physics.AddBox(size, at, 0f, BodyType.Static, _mat);
		list.Add(b);
	}

	public void DestroyWorldWalls() {
		for (int i = 0; i < _worldWalls.Count; i++) {
			if (_worldWalls[i].IsValid) _worldWalls[i].Destroy();
		}
		_worldWalls.Clear();
	}

	public void SetDuelBounds(Rect2 bounds) {
		if (bounds.Size.X <= 0f || bounds.Size.Y <= 0f) return;
		for (int i = 0; i < _duelWalls.Count; i++) {
			if (_duelWalls[i].IsValid) _duelWalls[i].Destroy();
		}
		_duelWalls.Clear();
		float l = bounds.Position.X, t = bounds.Position.Y;
		float w = bounds.Size.X, h = bounds.Size.Y;
		float r = l + w, b = t + h;
		float cx = (l + r) * 0.5f, cy = (t + b) * 0.5f;
		const float th = 30f;
		AddWall(_duelWalls, new Vector2F(th, h + th * 2f), new Vector2D(l - th * 0.5f, cy));
		AddWall(_duelWalls, new Vector2F(th, h + th * 2f), new Vector2D(r + th * 0.5f, cy));
		AddWall(_duelWalls, new Vector2F(w + th * 2f, th), new Vector2D(cx, t - th * 0.5f));
		AddWall(_duelWalls, new Vector2F(w + th * 2f, th), new Vector2D(cx, b + th * 0.5f));
	}

	// ---------------------------------------------------------------- ball lifecycle

	public void AddBall(Ball ball) {
		if (ball is null) return;
		Entity e = _ecs.Create(new BallComp { Ball = ball });
		_ballEntity[ball] = e;
		_balls.Add(ball);
		ball.Stage = BallStage.World;
		EnsureBody(ball);
	}

	private void EnsureBody(Ball ball) {
		if (_ballBody.ContainsKey(ball)) return;
		if (!ball.IsAlive || ball.Freeze) return;
		Vector2 p = ball.Position;
		Vector2 v = ball.Velocity;
		Body body = _physics.AddCircle(BallRadius, new Vector2D(p.X, p.Y), BodyType.Dynamic, _mat, density: 1f);
		body.SetMass(Mathf.Max(ball.Mass, 0.001f));
		body.Constraints = RigidbodyConstraints.FreezeRotation;
		body.SetLinearVelocity(new Vector2F(v.X, v.Y));
		_ballBody[ball] = body;
		_bodyToBall[body] = ball;
		_syncedPos[ball] = p;
		_syncedVel[ball] = v;
		body.OnCollisionEnter += c => OnBallContact(ball, c.Other);
	}

	private void OnBallContact(Ball owner, Body other) {
		if (owner is null || !owner.IsAlive) return;
		if (_bodyToBall.TryGetValue(other, out var otherBall) && otherBall is not null && otherBall.IsAlive) {
			_contacts.Add((owner, otherBall));
		}
	}

	private void RemoveBody(Ball ball) {
		if (!_ballBody.TryGetValue(ball, out Body body)) return;
		_ballBody.Remove(ball);
		_syncedPos.Remove(ball);
		_syncedVel.Remove(ball);
		if (_bodyToBall.TryGetValue(body, out var mapped) && ReferenceEquals(mapped, ball)) {
			_bodyToBall.Remove(body);
		}
		if (body.IsValid) body.Destroy();
	}

	public void NotifyDeath(Ball ball) {
		if (ball is null) return;
		RemoveBody(ball);
		_contacts.RemoveAll(c => ReferenceEquals(c.owner, ball) || ReferenceEquals(c.other, ball));
		_dead.Add((ball, 2f));
	}

	public void QueueDeferred(Action action) {
		if (action is not null) _deferred.Add(action);
	}

	public void DestroyNonFighters(ICollection<Ball> keep) {
		for (int i = _balls.Count - 1; i >= 0; i--) {
			Ball ball = _balls[i];
			if (ball.Stage != BallStage.World) continue;
			if (keep is not null && keep.Contains(ball)) continue;
			ball.MarkRemoved();
			GlData.UnregisterBall(ball);
			DestroyBall(ball);
		}
	}

	private void DestroyBall(Ball ball) {
		if (_renderCache.TryGetValue(ball, out var rc)) {
			if (rc.NameRid.IsValid) RenderingServer.FreeRid(rc.NameRid);
			if (rc.RealmRid.IsValid) RenderingServer.FreeRid(rc.RealmRid);
			if (rc.AgeRid.IsValid) RenderingServer.FreeRid(rc.AgeRid);
			_renderCache.Remove(ball);
		}
		if (ball is null) return;
		RemoveBody(ball);
		if (_ballEntity.TryGetValue(ball, out Entity e)) {
			_ballEntity.Remove(ball);
			_ecs.Destroy(e);
		}
		_syncedPos.Remove(ball);
		_syncedVel.Remove(ball);
		_balls.Remove(ball);
		_dead.RemoveAll(d => ReferenceEquals(d.ball, ball));
	}

	// ---------------------------------------------------------------- simulation

	private void PushDirty() {
		_ecs.Query(in _ballQuery, (ref BallComp comp) => {
			Ball ball = comp.Ball;
			if (ball is null) return;
			if (!ball.IsAlive || ball.Freeze) {
				RemoveBody(ball);
				return;
			}
			if (!_ballBody.TryGetValue(ball, out Body body)) {
				EnsureBody(ball);
				return;
			}
			if (!_syncedPos.TryGetValue(ball, out Vector2 sp) || sp != ball.Position) {
				body.SetPosition(new Vector2D(ball.Position.X, ball.Position.Y));
				_syncedPos[ball] = ball.Position;
			}
			if (!_syncedVel.TryGetValue(ball, out Vector2 sv) || sv != ball.Velocity) {
				body.SetLinearVelocity(new Vector2F(ball.Velocity.X, ball.Velocity.Y));
				_syncedVel[ball] = ball.Velocity;
			}
			if (Mathf.Abs(body.Mass - ball.Mass) > 0.0001f) {
				body.SetMass(Mathf.Max(ball.Mass, 0.001f));
			}
		});
	}

	private void SyncBackFromPhysics() {
		_ecs.Query(in _ballQuery, (ref BallComp comp) => {
			Ball ball = comp.Ball;
			if (ball is null) return;
			if (!_ballBody.TryGetValue(ball, out Body body)) return;
			Vector2D p = body.Position;
			Vector2F v = body.LinearVelocity;
			Vector2 pos = new((float)p.X, (float)p.Y);
			Vector2 vel = new((float)v.X, (float)v.Y);
			ball.Position = pos;
			ball.Velocity = vel;
			_syncedPos[ball] = pos;
			_syncedVel[ball] = vel;
		});
	}

	public override void _PhysicsProcess(double delta) {
		if (!_initialized) return;
		if (GetTree().Paused) return;
		float dt = (float)delta;
		if (dt <= 0f) return;
		if (ProfEnabled) _swPhys.Restart();
		PushDirty();
		if (!SkipPhysics) _physics.Step(dt);
		SyncBackFromPhysics();

		// 处理球-球接触事件（每个 body 自己的 OnCollisionEnter 各触发一次，等价原 Godot BodyEntered）。
		if (_contacts.Count > 0) {
			int count = _contacts.Count;
			var snapshot = count <= 16 ? _contacts.ToArray() : new (Ball, Ball)[count];
			if (count > 16) _contacts.CopyTo(snapshot);
			_contacts.Clear();
			for (int i = 0; i < count; i++) {
				var (owner, other) = snapshot[i];
				if (owner is null || other is null) continue;
				if (!owner.IsAlive || !other.IsAlive) continue;
				owner.OnBallEntered(other);
			}
		}

		// 属性提示动画推进（与原 Ball._PhysicsProcess 一致）。
		for (int i = 0; i < _balls.Count; i++) {
			Ball ball = _balls[i];
			if (ball.HasTips) ball.UpdateTips(dt);
		}

		// 死亡 2 秒后清理（原 FreeAfterDelay）。
		for (int i = _dead.Count - 1; i >= 0; i--) {
			var entry = _dead[i];
			float remain = entry.remaining - dt;
			if (remain <= 0f) {
				_dead.RemoveAt(i);
				DestroyBall(entry.ball);
			} else {
				_dead[i] = (entry.ball, remain);
			}
		}

		// 机缘出生点：碰撞事件 → 年度馈赠；位置同步回节点（GetOpportunityPointPosition）。
		if (_oppContacts.Count > 0) {
			int n = _oppContacts.Count;
			_oppSeen.Clear();
			for (int i = 0; i < n; i++) {
				Ball ball = _oppContacts[i];
				if (ball is not null && ball.IsAlive && _oppSeen.Add(ball)) {
					_main?.OnOpportunityPointBallEntered(ball);
				}
			}
			_oppContacts.Clear();
		}
		if (_opportunityPoint is not null && GodotObject.IsInstanceValid(_opportunityPoint) && _oppPointBody.IsValid) {
			Vector2D op = _oppPointBody.Position;
			_opportunityPoint.GlobalPosition = new Vector2((float)op.X, (float)op.Y);
		}

		DetectStationaryInteractions();
		if (ProfEnabled) { _swPhys.Stop(); _statPhys += _swPhys.Elapsed.TotalMilliseconds; }

		if (_deferred.Count > 0) {
			var actions = _deferred.ToArray();
			_deferred.Clear();
			for (int i = 0; i < actions.Length; i++) actions[i]?.Invoke();
		}
	}

	private void DetectStationaryInteractions() {
		if (_main is null || !GodotObject.IsInstanceValid(_main)) return;
		Node? map = _main.地图;
		if (map is null || !GodotObject.IsInstanceValid(map) || !map.IsInsideTree()) return;
		var children = map.GetChildren();
		if (children.Count == 0) return;
		int ballCount = _balls.Count;
		for (int ci = 0; ci < children.Count; ci++) {
			Node child = children[ci];
			if (child is 机缘 opp) {
				if (opp.IsQueuedForDeletion()) continue;
				Vector2 op = opp.GlobalPosition;
				const float reach = 26f + BallRadius;
				float reach2 = reach * reach;
				for (int bi = 0; bi < ballCount; bi++) {
					Ball ball = _balls[bi];
					if (!ball.IsAlive || ball.Stage != BallStage.World) continue;
					if (ball.Position.DistanceSquaredTo(op) <= reach2) opp.OnBallEntered(ball);
				}
			} else if (child is 传承 inherit) {
				if (inherit.IsQueuedForDeletion()) continue;
				Vector2 cp = inherit.GlobalPosition;
				for (int bi = 0; bi < ballCount; bi++) {
					Ball ball = _balls[bi];
					if (!ball.IsAlive || ball.Stage != BallStage.World) continue;
					if (CircleIntersectsRect(ball.Position, cp, 10f, 10f)) inherit.OnBallEntered(ball);
				}
			} else if (child is 禁地 ruin) {
				if (ruin.IsQueuedForDeletion()) continue;
				Vector2 cp = ruin.GlobalPosition;
				for (int bi = 0; bi < ballCount; bi++) {
					Ball ball = _balls[bi];
					if (!ball.IsAlive || ball.Stage != BallStage.World) continue;
					if (CircleIntersectsRect(ball.Position, cp, 10f, 10f)) ruin.OnBallEntered(ball);
				}
			}
		}
	}

	private static bool CircleIntersectsRect(Vector2 center, Vector2 rectCenter, float halfW, float halfH) {
		float dx = Mathf.Max(Mathf.Abs(center.X - rectCenter.X) - halfW, 0f);
		float dy = Mathf.Max(Mathf.Abs(center.Y - rectCenter.Y) - halfH, 0f);
		return dx * dx + dy * dy <= BallRadius * BallRadius;
	}

	// ---------------------------------------------------------------- rendering

	private void InitializeRendering() {
		_group0 = CreateGroup(GetCanvasItem());
		_showcaseCanvas = new CanvasLayer { Name = "BallWorldShowcase", Layer = 3 };
		AddChild(_showcaseCanvas);
		_showcaseRoot = new Node2D { Name = "Root" };
		_showcaseCanvas.AddChild(_showcaseRoot);
		_group1 = CreateGroup(_showcaseRoot.GetCanvasItem());
	}

	private RenderGroup CreateGroup(Rid parentCanvasRid) {
		var g = new RenderGroup();

		Shader glowShader = new() { Code = GlowShaderCode };
		Shader cultShader = new() { Code = CultivationShaderCode };
		Shader bodyShader = new() { Code = CircleShaderCode };

		g.GlowMat = new ShaderMaterial { Shader = glowShader };
		g.CultMat = new ShaderMaterial { Shader = cultShader };
		g.CultMat.SetShaderParameter("outer_radius", 0.8f);
		g.CultMat.SetShaderParameter("inner_radius", 0.95f);
		g.CultMat.SetShaderParameter("turn", 0.0f);
		g.CultMat.SetShaderParameter("blur", 0.05f);
		g.BodyMat = new ShaderMaterial { Shader = bodyShader };
		g.BodyMat.SetShaderParameter("outer_radius", 0.0f);
		g.BodyMat.SetShaderParameter("inner_radius", 0.98f);
		g.BodyMat.SetShaderParameter("turn", 0.0f);
		g.BodyMat.SetShaderParameter("blur", 0.05f);
		g.BodyMat.SetShaderParameter("fill_ratio", 1.0f);

		g.GlowQuad = new QuadMesh { Size = new Vector2(84f, 84f), FlipFaces = true };
		g.CultQuad = new QuadMesh { Size = new Vector2(55f, 55f), FlipFaces = true };
		g.BodyQuad = new QuadMesh { Size = new Vector2(40f, 40f), FlipFaces = true };

		g.GlowMM = CreateMultiMesh(g.GlowQuad, useCustomData: true);
		g.CultMM = CreateMultiMesh(g.CultQuad, useCustomData: true);
		g.BodyMM = CreateMultiMesh(g.BodyQuad, useCustomData: false);
		g.GlowMMRid = g.GlowMM.GetRid();
		g.CultMMRid = g.CultMM.GetRid();
		g.BodyMMRid = g.BodyMM.GetRid();

		g.GlowStride = 16;
		g.CultStride = 16;
		g.BodyStride = 12;
		g.GlowBuf = new float[MaxInstances * g.GlowStride];
		g.CultBuf = new float[MaxInstances * g.CultStride];
		g.BodyBuf = new float[MaxInstances * g.BodyStride];

		g.GlowRid = CreateCanvasRid(parentCanvasRid, g.GlowMat.GetRid(), 3);
		g.CultRid = CreateCanvasRid(parentCanvasRid, g.CultMat.GetRid(), 4);
		g.BodyRid = CreateCanvasRid(parentCanvasRid, g.BodyMat.GetRid(), 5);
		g.TextRid = CreateCanvasRid(parentCanvasRid, default, 12);
		g.BadgeRid = CreateCanvasRid(parentCanvasRid, default, 16);
		return g;
	}

	private static MultiMesh CreateMultiMesh(QuadMesh quad, bool useCustomData) {
		var mm = new MultiMesh {
			TransformFormat = MultiMesh.TransformFormatEnum.Transform2D,
			UseColors = true,
			UseCustomData = useCustomData,
			Mesh = quad
		};
		// UseColors / UseCustomData 必须在 InstanceCount 设置之前。
		mm.InstanceCount = MaxInstances;
		mm.VisibleInstanceCount = 0;
		return mm;
	}

	private static Rid CreateCanvasRid(Rid parentCanvasRid, Rid materialRid, int zIndex) {
		Rid rid = RenderingServer.CanvasItemCreate();
		RenderingServer.CanvasItemSetParent(rid, parentCanvasRid);
		RenderingServer.CanvasItemSetZIndex(rid, zIndex);
		if (materialRid.IsValid) RenderingServer.CanvasItemSetMaterial(rid, materialRid);
		RenderingServer.CanvasItemSetVisible(rid, true);
		return rid;
	}

	public void SetFxTime(float t) {
		if (_group0 is null) return;
		_group0.GlowMat.SetShaderParameter("fx_time", t);
		_group1.GlowMat.SetShaderParameter("fx_time", t);
	}

	public float GetStringWidth(string text, int fontSize) {
		if (string.IsNullOrEmpty(text) || _font is null) return 0f;
		return _font.GetStringSize(text, HorizontalAlignment.Left, -1, fontSize).X;
	}

	public override void _Process(double delta) {
		if (!_initialized) return;
		if (SkipRender) { if (ProfEnabled) AccumProf(delta, 0, 0, 0); return; }
		bool prof = ProfEnabled;
		if (prof) _swRender.Restart();
		RenderShapes();
		double totalMs = prof ? _swRender.Elapsed.TotalMilliseconds : 0;
		if (prof) AccumProf(delta, totalMs, _statLastShapeMs, _statLastTextMs);
	}

	private void AccumProf(double delta, double totalMs, double shapeMs, double textMs) {
		_statRender += totalMs;
		_statText += 0;
		_statBadge += 0;
		_statTotalShape += shapeMs;
		_statTotalText += textMs;
		_statFrames++;
		_statTimer += delta;
		if (_statTimer >= 4.0) {
			GD.Print($"[ECSPROF] fps={_statFrames / _statTimer:F1} render={_statRender / _statFrames:F2}ms/f shape(mm)={_statTotalShape / _statFrames:F2}ms/f text={_statTotalText / _statFrames:F2}ms/f phys={_statPhys / _statFrames:F2}ms/f balls={_balls.Count}");
			_statFrames = 0; _statTimer = 0; _statRender = 0; _statPhys = 0; _statText = 0; _statBadge = 0; _statTotalShape = 0; _statTotalText = 0;
		}
	}

	/// <summary>写入 MultiMesh 并提交几何层，返回耗时（ms）。</summary>
	private double _statLastTextMs;
	private double _statLastShapeMs;
	private void RenderShapes() {
		bool prof = ProfEnabled;
		double t0 = prof ? _swRender.Elapsed.TotalMilliseconds : 0;
		if (_main is null || !GodotObject.IsInstanceValid(_main)) { _statLastShapeMs = 0; _statLastTextMs = 0; return; }
		_renderStamp++;
		bool rootValid = _gameplayRoot is not null && GodotObject.IsInstanceValid(_gameplayRoot);
		bool rootVisible = rootValid && _gameplayRoot.Visible;
		float rootAlpha = rootValid ? _gameplayRoot.Modulate.A : 1f;

		RenderGroup g0 = _group0, g1 = _group1;
		ClearShapes(g0);
		ClearShapes(g1);

		int count = _balls.Count;
		for (int i = 0; i < count; i++) {
			Ball b = _balls[i];
			if (!b.IsAlive || !b.Visible) continue;
			bool showcase = b.Stage == BallStage.Showcase;
			float alpha = 1f;
			if (!showcase && b.Stage == BallStage.World) {
				if (!rootVisible) continue;
				alpha = rootAlpha;
			}
			if (alpha <= 0.0001f) continue;
			RenderGroup g = showcase ? g1 : g0;
			Color modulate = b.Modulate;
			modulate.A *= alpha;
			Color baseColor = modulate * b.BodyColor;
			Color glowColor = baseColor * b.GlowModulate;
			Vector2 pos = b.Position;
			WriteGlow(g, pos, b.GlowScale, glowColor, b.GlowHitStart);
			WriteBody(g, pos, baseColor);
			if (!b.禁忌) WriteCult(g, pos, Mathf.Clamp(b.CultivationFill, 0f, 1f), baseColor);
		}
		if (!SkipMulti) {
			FinishGroup(g0);
			FinishGroup(g1);
		}
		_statLastShapeMs = prof ? _swRender.Elapsed.TotalMilliseconds - t0 : 0;

		// 文字层（文本+徽章+提示）
		RenderingServer.CanvasItemClear(g0.TextRid);
		RenderingServer.CanvasItemClear(g0.BadgeRid);
		RenderingServer.CanvasItemClear(g1.TextRid);
		RenderingServer.CanvasItemClear(g1.BadgeRid);
		double tText0 = prof ? _swRender.Elapsed.TotalMilliseconds : 0;
		for (int i = 0; i < count; i++) {
			Ball b = _balls[i];
			if (!b.IsAlive || !b.Visible) continue;
			bool showcase = b.Stage == BallStage.Showcase;
			float alpha = 1f;
			if (!showcase && b.Stage == BallStage.World) {
				if (!rootVisible) continue;
				alpha = rootAlpha;
			}
			if (alpha <= 0.0001f) continue;
			RenderGroup g = showcase ? g1 : g0;
			Color modulate = b.Modulate;
			modulate.A *= alpha;
			Color bodyMod = b.BodyColor * modulate;
			if (!SkipText) DrawTexts(g, b, modulate, bodyMod);
			if (!SkipBadge && b.BadgeVisible) DrawBadge(g.BadgeRid, b);
			if (b.HasTips) DrawTips(g.TextRid, b, modulate);
			if (!SkipText && !b.HasTips) {
				if (_renderCache.TryGetValue(b, out var cacheH) && cacheH.NameRid.IsValid) { }
			}
		}
		_statLastTextMs = prof ? _swRender.Elapsed.TotalMilliseconds - tText0 : 0;
	}

	private static void ClearShapes(RenderGroup g) {
		g.GlowCount = 0;
		g.CultCount = 0;
		g.BodyCount = 0;
		RenderingServer.CanvasItemClear(g.GlowRid);
		RenderingServer.CanvasItemClear(g.CultRid);
		RenderingServer.CanvasItemClear(g.BodyRid);
	}

	private static void WriteTransform(float[] buf, int offset, Vector2 pos, float scale) {
		buf[offset + 0] = scale;
		buf[offset + 1] = 0f;
		buf[offset + 2] = 0f;
		buf[offset + 3] = pos.X;
		buf[offset + 4] = 0f;
		buf[offset + 5] = scale;
		buf[offset + 6] = 0f;
		buf[offset + 7] = pos.Y;
	}

	private static void WriteColor(float[] buf, int offset, Color c) {
		buf[offset + 0] = c.R;
		buf[offset + 1] = c.G;
		buf[offset + 2] = c.B;
		buf[offset + 3] = c.A;
	}

	private static void WriteGlow(RenderGroup g, Vector2 pos, float scale, Color color, float hitStart) {
		if (g.GlowCount >= MaxInstances) return;
		int o = g.GlowCount * g.GlowStride;
		WriteTransform(g.GlowBuf, o, pos, scale);
		WriteColor(g.GlowBuf, o + 8, color);
		g.GlowBuf[o + 12] = hitStart;
		g.GlowBuf[o + 13] = 0f;
		g.GlowBuf[o + 14] = 0f;
		g.GlowBuf[o + 15] = 0f;
		g.GlowCount++;
	}

	private static void WriteCult(RenderGroup g, Vector2 pos, float fill, Color color) {
		if (g.CultCount >= MaxInstances) return;
		int o = g.CultCount * g.CultStride;
		WriteTransform(g.CultBuf, o, pos, 1f);
		WriteColor(g.CultBuf, o + 8, color);
		g.CultBuf[o + 12] = fill;
		g.CultBuf[o + 13] = 0f;
		g.CultBuf[o + 14] = 0f;
		g.CultBuf[o + 15] = 0f;
		g.CultCount++;
	}

	private static void WriteBody(RenderGroup g, Vector2 pos, Color color) {
		if (g.BodyCount >= MaxInstances) return;
		int o = g.BodyCount * g.BodyStride;
		WriteTransform(g.BodyBuf, o, pos, 1f);
		WriteColor(g.BodyBuf, o + 8, color);
		g.BodyCount++;
	}

	private static void FinishGroup(RenderGroup g) {
		FinishLayer(g, g.GlowMM, g.GlowMMRid, g.GlowBuf, g.GlowCount, g.GlowRid);
		FinishLayer(g, g.CultMM, g.CultMMRid, g.CultBuf, g.CultCount, g.CultRid);
		FinishLayer(g, g.BodyMM, g.BodyMMRid, g.BodyBuf, g.BodyCount, g.BodyRid);
	}

	private static void FinishLayer(RenderGroup g, MultiMesh mm, Rid mmRid, float[] buf, int count, Rid canvasRid) {
		RenderingServer.MultimeshSetBuffer(mmRid, buf);
		RenderingServer.MultimeshSetVisibleInstances(mmRid, count);
		if (count > 0) RenderingServer.CanvasItemAddMultimesh(canvasRid, mmRid, default);
	}

	private Rid EnsureTextRid(ref Rid rid, Rid parentTextRid) {
		if (!rid.IsValid) {
			rid = RenderingServer.CanvasItemCreate();
			RenderingServer.CanvasItemSetParent(rid, parentTextRid);
			RenderingServer.CanvasItemSetVisible(rid, true);
		}
		return rid;
	}

	private static Transform2D Translation(Vector2 pos) => new(Vector2.Right, Vector2.Down, pos);

	private void DrawTexts(RenderGroup g, Ball b, Color modulate, Color bodyMod) {
		if (!_renderCache.TryGetValue(b, out var cache)) {
			cache = new BallRenderCache();
			_renderCache[b] = cache;
		}
		Vector2 pos = b.Position;
		Transform2D xform = Translation(pos);
		Font font = _font;
		bool taboo = b.禁忌;
		int realm = (int)b.境界;

		// 名字：白字/黑描边 8，字号 25，只乘 ball.Modulate（挂在球根）。
		string name = b.名字;
		if (!string.IsNullOrEmpty(name)) {
			Rid rid = EnsureTextRid(ref cache.NameRid, g.TextRid);
			if (cache.NameText != name) {
				cache.NameText = name;
				RebuildNameText(rid, font, name);
			}
			RenderingServer.CanvasItemSetVisible(rid, true);
			RenderingServer.CanvasItemSetTransform(rid, xform);
			RenderingServer.CanvasItemSetModulate(rid, modulate);
		} else if (cache.NameRid.IsValid) {
			RenderingServer.CanvasItemSetVisible(cache.NameRid, false);
		}

		// 境界：乘 BodyColor*Modulate。
		int rfs = taboo ? 20 : 16 + realm * 2;
		string realmText = b.RealmName;
		if (string.IsNullOrEmpty(realmText) && taboo) realmText = 设定.禁忌境界名;
		if (!string.IsNullOrEmpty(realmText)) {
			Rid rid = EnsureTextRid(ref cache.RealmRid, g.TextRid);
			if (cache.RealmText != realmText || cache.RealmFontSize != rfs) {
				cache.RealmText = realmText;
				cache.RealmFontSize = rfs;
				RebuildRealmText(rid, font, realmText, rfs, taboo, realm);
			}
			RenderingServer.CanvasItemSetVisible(rid, true);
			RenderingServer.CanvasItemSetTransform(rid, xform);
			RenderingServer.CanvasItemSetModulate(rid, bodyMod);
		} else if (cache.RealmRid.IsValid) {
			RenderingServer.CanvasItemSetVisible(cache.RealmRid, false);
		}

		// 年龄：默认字号 16，outline 5，乘 BodyColor*Modulate。
		string ageText = b.AgeText;
		if (!string.IsNullOrEmpty(ageText)) {
			Rid rid = EnsureTextRid(ref cache.AgeRid, g.TextRid);
			if (cache.AgeText != ageText) {
				cache.AgeText = ageText;
				RebuildAgeText(rid, font, ageText);
			}
			RenderingServer.CanvasItemSetVisible(rid, true);
			RenderingServer.CanvasItemSetTransform(rid, xform);
			RenderingServer.CanvasItemSetModulate(rid, bodyMod);
		} else if (cache.AgeRid.IsValid) {
			RenderingServer.CanvasItemSetVisible(cache.AgeRid, false);
		}
	}

	private static void RebuildNameText(Rid rid, Font font, string name) {
		RenderingServer.CanvasItemClear(rid);
		const int fs = 25;
		const float w = 200f;
		float asc = font.GetAscent(fs);
		float desc = font.GetDescent(fs);
		float baseY = (asc - desc) * 0.5f;
		float x = -w * 0.5f;
		font.DrawStringOutline(rid, new Vector2(x, baseY), name, HorizontalAlignment.Center, w, fs, 8, Colors.Black, _jst, _dir, _orient);
		font.DrawString(rid, new Vector2(x, baseY), name, HorizontalAlignment.Center, w, fs, Colors.White, _jst, _dir, _orient);
	}

	private static void RebuildRealmText(Rid rid, Font font, string text, int rfs, bool taboo, int realm) {
		RenderingServer.CanvasItemClear(rid);
		Color outlineBase = taboo ? new Color(0.10f, 0.11f, 0.14f) : new Color(realm / 10f, realm / 10f, realm / 10f);
		Color fillBase = taboo ? new Color(0.90f, 0.92f, 0.96f) : Colors.White;
		const float w = 160f;
		float asc = font.GetAscent(rfs);
		float desc = font.GetDescent(rfs);
		float baseY = -38f + (asc - desc) * 0.5f;
		float x = -w * 0.5f;
		font.DrawStringOutline(rid, new Vector2(x, baseY), text, HorizontalAlignment.Center, w, rfs, 8, outlineBase, _jst, _dir, _orient);
		font.DrawString(rid, new Vector2(x, baseY), text, HorizontalAlignment.Center, w, rfs, fillBase, _jst, _dir, _orient);
	}

	private static void RebuildAgeText(Rid rid, Font font, string text) {
		RenderingServer.CanvasItemClear(rid);
		const int afs = 16;
		const float w = 160f;
		float asc = font.GetAscent(afs);
		float desc = font.GetDescent(afs);
		float baseY = 40f + (asc - desc) * 0.5f;
		float x = -w * 0.5f;
		font.DrawStringOutline(rid, new Vector2(x, baseY), text, HorizontalAlignment.Center, w, afs, 5, new Color(0.243137f, 0.243137f, 0.243137f), _jst, _dir, _orient);
		font.DrawString(rid, new Vector2(x, baseY), text, HorizontalAlignment.Center, w, afs, Colors.White, _jst, _dir, _orient);
	}

	private void DrawTips(Rid rid, Ball b, Color modulate) {
		Vector2 pos = b.Position;
		Color tipColor = b.TipColor * modulate;
		const TextServer.JustificationFlag jst = TextServer.JustificationFlag.None;
		const TextServer.Direction dir = TextServer.Direction.Auto;
		const TextServer.Orientation orient = TextServer.Orientation.Horizontal;
		const int fs = 16;
		Ball.DrawTipList(this, rid, b, b.TipsUp, pos, tipColor, modulate, fs, jst, dir, orient);
		Ball.DrawTipList(this, rid, b, b.TipsDown, pos, tipColor, modulate, fs, jst, dir, orient);
	}

	private void DrawBadge(Rid rid, Ball b) {
		Span<BallBadge.IconKind> icons = stackalloc BallBadge.IconKind[4];
		int count = BallBadge.CollectIcons(b.开道者, b.LeaderMask, icons);
		if (count == 0) return;
		float contentWidth = BallBadge.ContentWidth(icons);
		float plateWidth = contentWidth + BallBadge.PlatePadX * 2f;
		float halfWidth = plateWidth * 0.5f;
		Vector2 ballPos = b.Position;
		bool above = BallBadge.IsAbove(ballPos.Y);
		float realmTop = above ? BallBadge.RealmLabelTop : 0f;
		float plateTop = BallBadge.PlateTopFor(above);
		float centerOffset = BallBadge.ComputeCenterOffset(ballPos.X, halfWidth);
		float plateLeft = -halfWidth + centerOffset;

		Vector2 to = ballPos + new Vector2(centerOffset, plateTop);
		// 连接线
		if (above) {
			RenderingServer.CanvasItemAddLine(rid, ballPos + new Vector2(centerOffset, plateTop + BallBadge.PlateHeight + 1f),
				ballPos + new Vector2(0f, realmTop - 1f), BallBadge.Connector, 1.3f, true);
		} else {
			RenderingServer.CanvasItemAddLine(rid, ballPos + new Vector2(0f, BallBadge.LabelBottom + 1f),
				ballPos + new Vector2(centerOffset, plateTop - 1f), BallBadge.Connector, 1.3f, true);
		}

		// 牌匾（圆角 StyleBoxFlat）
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
		_plateStyle.Draw(rid, new Rect2(new Vector2(to.X + plateLeft, to.Y + plateTop - ballPos.Y), new Vector2(plateWidth, BallBadge.PlateHeight)));

		float x = plateLeft + BallBadge.PlatePadX;
		for (int i = 0; i < count; i++) {
			BallBadge.IconKind kind = icons[i];
			float half = BallBadge.HalfWidth(kind);
			Vector2 center = new Vector2(ballPos.X + x + half, ballPos.Y + plateTop + BallBadge.PlateHeight * 0.5f);
			switch (kind) {
				case BallBadge.IconKind.Seal: DrawSeal(rid, center); break;
				case BallBadge.IconKind.Crown: DrawCrown(rid, center); break;
				case BallBadge.IconKind.Blades: DrawCrossedBlades(rid, center); break;
				case BallBadge.IconKind.Gem: DrawJadeGem(rid, center); break;
			}
			x += half * 2f + BallBadge.IconGap;
		}
	}

	private static StyleBoxFlat _plateStyle;

	private void DrawSeal(Rid rid, Vector2 center) {
		float radius = 12.5f;
		RenderingServer.CanvasItemAddCircle(rid, center, radius, BallBadge.Ink, true);
		// DrawArc(center, 11.5, 0, Tau, 28, Gold, 2.6, true) 用折线近似
		const float r = 11.5f;
		const int n = 28;
		var pts = new Vector2[n + 1];
		var cols = new Color[n + 1];
		for (int i = 0; i <= n; i++) {
			float a = i * Mathf.Tau / n;
			pts[i] = new Vector2(center.X + Mathf.Cos(a) * r, center.Y + Mathf.Sin(a) * r);
			cols[i] = BallBadge.Gold;
		}
		RenderingServer.CanvasItemAddPolyline(rid, pts, cols, 2.6f, true);
		Font font = _fallbackFont;
		Vector2 size = font.GetStringSize("道", HorizontalAlignment.Left, -1, 17);
		float baseline = font.GetAscent(17) - font.GetDescent(17);
		font.DrawString(rid, new Vector2(center.X - size.X * 0.5f, center.Y + baseline * 0.5f), "道", HorizontalAlignment.Left,
			-1, 17, BallBadge.GoldSoft, TextServer.JustificationFlag.None, TextServer.Direction.Auto, TextServer.Orientation.Horizontal);
	}

	private static void FillPolygon(Rid rid, Vector2[] points, Color color) {
		var cols = new Color[points.Length];
		for (int i = 0; i < cols.Length; i++) cols[i] = color;
		RenderingServer.CanvasItemAddPolygon(rid, points, cols, Array.Empty<Vector2>(), default);
	}

	private void DrawCrown(Rid rid, Vector2 center) {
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
		for (int i = 0; i < points.Length; i++) outline[i] = center + (points[i] - center) * 1.16f;
		FillPolygon(rid, outline, BallBadge.Ink);
		FillPolygon(rid, points, BallBadge.CrownGold);
		RenderingServer.CanvasItemAddLine(rid, new Vector2(center.X - 8f, center.Y + 5.8f), new Vector2(center.X + 8f, center.Y + 5.8f),
			new Color(0.35f, 0.24f, 0.08f, 0.9f), 1.9f, true);
	}

	private static void DrawCrossedBlades(Rid rid, Vector2 center) {
		Vector2 a0 = new(center.X - 8.5f, center.Y + 10f);
		Vector2 a1 = new(center.X + 8.5f, center.Y - 10.5f);
		Vector2 b0 = new(center.X + 8.5f, center.Y + 10f);
		Vector2 b1 = new(center.X - 8.5f, center.Y - 10.5f);
		RenderingServer.CanvasItemAddLine(rid, a0, a1, BallBadge.Ink, 5.8f, true);
		RenderingServer.CanvasItemAddLine(rid, b0, b1, BallBadge.Ink, 5.8f, true);
		RenderingServer.CanvasItemAddLine(rid, a0, a1, BallBadge.BladeRed, 3.2f, true);
		RenderingServer.CanvasItemAddLine(rid, b0, b1, BallBadge.BladeRed, 3.2f, true);
		RenderingServer.CanvasItemAddLine(rid, new Vector2(center.X - 8.5f, center.Y + 6f), new Vector2(center.X - 2.5f, center.Y + 9.5f), BallBadge.Gold, 2.6f, true);
		RenderingServer.CanvasItemAddLine(rid, new Vector2(center.X + 8.5f, center.Y + 6f), new Vector2(center.X + 2.5f, center.Y + 9.5f), BallBadge.Gold, 2.6f, true);
	}

	private static void DrawJadeGem(Rid rid, Vector2 center) {
		Vector2[] gem = [
			new(center.X, center.Y - 11f),
			new(center.X + 8.5f, center.Y),
			new(center.X, center.Y + 11f),
			new(center.X - 8.5f, center.Y)
		];
		var outline = new Vector2[gem.Length];
		for (int i = 0; i < gem.Length; i++) outline[i] = center + (gem[i] - center) * 1.22f;
		FillPolygon(rid, outline, BallBadge.Ink);
		FillPolygon(rid, gem, BallBadge.Jade);
		Vector2[] inner = [
			new(center.X, center.Y - 5.2f),
			new(center.X + 3.8f, center.Y),
			new(center.X, center.Y + 5.2f),
			new(center.X - 3.8f, center.Y)
		];
		FillPolygon(rid, inner, BallBadge.JadeLight);
		RenderingServer.CanvasItemAddLine(rid, new Vector2(center.X, center.Y - 8f), new Vector2(center.X - 2.6f, center.Y - 2.6f),
			new Color(1f, 1f, 1f, 0.7f), 1.4f, true);
	}

	public override void _ExitTree() {
		if (!_initialized) return;
		_initialized = false;
		for (int i = 0; i < _worldWalls.Count; i++) if (_worldWalls[i].IsValid) _worldWalls[i].Destroy();
		for (int i = 0; i < _duelWalls.Count; i++) if (_duelWalls[i].IsValid) _duelWalls[i].Destroy();
		foreach (var kv in _ballBody) if (kv.Value.IsValid) kv.Value.Destroy();
		if (_oppPointBody.IsValid) _oppPointBody.Destroy();
		_ballBody.Clear();
		_bodyToBall.Clear();
		_ballEntity.Clear();
		_balls.Clear();
		_contacts.Clear();
		_dead.Clear();
		_deferred.Clear();
		if (_group0 is not null) FreeGroup(_group0);
		if (_group1 is not null) FreeGroup(_group1);
	}

	private static void FreeGroup(RenderGroup g) {
		foreach (Rid rid in new[] { g.GlowRid, g.CultRid, g.BodyRid, g.TextRid, g.BadgeRid }) {
			if (rid.IsValid) RenderingServer.FreeRid(rid);
		}
	}
}
