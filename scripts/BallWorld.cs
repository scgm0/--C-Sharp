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

	public static bool IsFieldWorldValid() => Host is not null && Host.IsFieldWorldValid();
	public static void SpawnOpportunity(Vector2 pos, double 灵机, double 慧根, double 续命, double 凝脉, double 攻击, bool isPercent)
		=> Host?.SpawnOpportunity(pos, 灵机, 慧根, 续命, 凝脉, 攻击, isPercent);
	public static void SpawnInheritance(Vector2 pos, string 名字, string 身份, 设定.属性值 属性, double Duration)
		=> Host?.SpawnInheritance(pos, 名字, 身份, 属性, Duration);
	public static void SpawnRuin(Vector2 pos, string 名字, 设定.属性值 属性)
		=> Host?.SpawnRuin(pos, 名字, 属性);
	public static void SetFieldAnnouncementDim(bool hasAnnouncement, IReadOnlyList<AnnouncementSubjectSnapshot> subjects)
		=> Host?.SetFieldAnnouncementDim(hasAnnouncement, subjects);
	public static bool TryGetFieldPosition(ulong id, out Vector2 pos, out bool alive) {
		if (Host is not null) return Host.TryGetFieldPosition(id, out pos, out alive);
		pos = default;
		alive = false;
		return false;
	}
	public static void ClearFieldObjects() => Host?.ClearFieldObjects();

	public static void MarkActive(Ball ball) => Host?.MarkActive(ball);
	public static void MoveToRosterEnd(Ball ball) => Host?.MoveToRosterEnd(ball);
	public static void ForgetBall(Ball ball) => Host?.ForgetBall(ball);
	public static void ClearRoster() => Host?.ClearRoster();
	public static int CopyActiveBallsTo(List<Ball> destination) => Host?.CopyActiveBallsTo(destination) ?? 0;
}

/// <summary>
/// 场景物件（机缘/传承/禁地）的渲染与粒子状态；由 BallWorldHost 创建/驱动/释放。
/// 全部使用持久 CanvasItem RID：每帧只 Clear + AddMesh/AddParticles，不持有任何场景节点。
/// </summary>
internal sealed class FieldVisual {
	public Rid RingRid, CoreRid;            // 机缘 z=0
	public Rid AuraRid, SquareRid, TimerRid, GrowthRingRid, ParticleLayerRid; // 传承/禁地 z=-1
	public Rid ParticleRid;                 // 禁地 GPUParticles2D 等价
	public ShaderMaterial RingMat = null!, CoreMat = null!;
	public ShaderMaterial AuraMat = null!, TimerMat = null!, GrowthRingMat = null!;
	public bool LastEmitting;
	public int LastAmount = -1;
	public bool HasLastPosition;
	public Vector2 LastPosition;
	public float LastTimerValue = -1f;
	public float LastGrowthValue = -1f;
	public int LastFlashGrowth = -2;
	public float LastFlashPulse = -1f;
	public void Dispose() {
		if (ParticleRid.IsValid) RenderingServer.FreeRid(ParticleRid);
		ParticleRid = default;
		foreach (Rid rid in new[] { RingRid, CoreRid, AuraRid, SquareRid, TimerRid, GrowthRingRid, ParticleLayerRid }) {
			if (rid.IsValid) RenderingServer.FreeRid(rid);
		}
		RingRid = CoreRid = AuraRid = SquareRid = TimerRid = GrowthRingRid = ParticleLayerRid = default;
		RingMat = CoreMat = AuraMat = TimerMat = GrowthRingMat = null!;
	}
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
		public Body Body;
		public Vector2 SyncedPos;
		public Vector2 SyncedVel;
		public float SyncedMass;
		/// <summary>花名册顺序（出生 / 决斗重排时递增）；同序时按实体 Id 保证确定性。</summary>
		public long RosterOrder;
	}

	// ECS 组件：死亡延迟清理计时（替代原宿主 _dead 列表）
	private struct DeadComp {
		public float Remaining;
	}

	// ECS 组件：场景物件（机缘/传承/禁地）引用，替代宿主三列表
	private struct OpportunityComp {
		public 机缘 Obj;
	}
	private struct InheritanceComp {
		public 传承 Obj;
	}
	private struct RuinComp {
		public 禁地 Obj;
	}

	private const int MaxInstances = 256;
	private const float BallRadius = 19.5f;
	// 禁地引力场：原 Godot Area2D 圆半径 60 与球 r=19.5 的形状重叠 → 球心距 ≤ 79.5 生效。
	private const float RuinGravityRadius = 60f + BallRadius;
	// 原 Godot gravity_point_unit_distance = 40 → 40² = 1600。
	private const float RuinGravityUnitDistSq = 40f * 40f;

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
		public bool Taboo;
		public Color BodyColor;
		public Rid NameRid;
		public Rid NameParentRid;
		public Rid InfoRid;
		public Rid InfoParentRid;
		public int DrawOrder;
		public Color LastModulate;
		public bool HasNameModulate;
		public bool HasInfoModulate;
		public bool HasNameVisible;
		public bool HasInfoVisible;
	}
	private int _nextTextOrder;
	private readonly Dictionary<Ball, BallRenderCache> _renderCache = new(256);
	private struct VisibleBall {
		public Ball Ball;
		public byte Group; // 0 = _group0，1 = _group1（展示）
		public Color Modulate;
		public Color BodyMod;
	}
	private readonly List<VisibleBall> _visible = new(256);

	private sealed class RenderGroup {
		public float[] GlowBuf = null!;
		public float[] CultBuf = null!;
		public float[] BodyBuf = null!;
		public int GlowStride, CultStride, BodyStride;
		public int GlowCount, CultCount, BodyCount;
		public Rid GlowRid, CultRid, InfoRid, BodyRid, TipRid, NameRid, BadgeRid;
		public Rid GlowMMRid, CultMMRid, BodyMMRid;
		public ShaderMaterial GlowMat = null!, CultMat = null!, BodyMat = null!;
		public MultiMesh GlowMM = null!, CultMM = null!, BodyMM = null!;
		public QuadMesh GlowQuad = null!, CultQuad = null!, BodyQuad = null!;
	}

	private Arch.Core.World _ecs = null!;
	private PhysicsWorld2D _physics = null!;
	private QueryDescription _ballQuery;
	private QueryDescription _deadQuery;
	private QueryDescription _opportunityQuery;
	private QueryDescription _inheritanceQuery;
	private QueryDescription _ruinQuery;
	private readonly Material2D _mat = new(0f, 1f, 0f);

	private readonly Dictionary<Body, Ball> _bodyToBall = new(256);
	private readonly Dictionary<Ball, Entity> _ballEntity = new(256);
	private int _ballCount;
	private readonly List<Ball> _ballScratch = new(256);
	// 花名册（原 GlData.活跃武者）作为 ECS BallComp 的派生视图：RosterOrder 由 MarkActive/MoveToRosterEnd 分配。
	private long _rosterSeq;
	private int _rosterVersion = 1;
	private int _rosterCacheVersion;
	private readonly List<Ball> _rosterCache = new(256);
	private readonly List<(long Order, Ball Ball)> _rosterSortScratch = new(256);
	private readonly List<Ball> _deadScratch = new(16);
	private readonly List<Entity> _fieldRemoveScratch = new(16);
	private readonly List<(Ball owner, Ball other)> _contacts = new(64);
	private readonly List<(Ball owner, Ball other)> _contactScratch = new(64);
	// 每物理步每对碰撞球只把第一条回调视为“先回调方”（对方速度取碰撞前值），复现原 Godot 逐体同步时序。
	private readonly HashSet<(ulong, ulong)> _contactPairs = new(64);
	private readonly List<(Vector2 Pos, float Gravity)> _ruinGravityScratch = new(8);
	private readonly List<Action> _deferred = new(8);
	private readonly List<Action> _deferredScratch = new(8);
	private ChunkForEach<BallComp> _pushChunk = null!;
	private ChunkForEach<BallComp> _syncChunk = null!;
	private const float FixedStep = 1f / 60f;
	private float _accum;
	private readonly List<Ball> _oppContacts = new(8);
	private readonly HashSet<Ball> _oppSeen = new(16);
	private readonly List<Body> _worldWalls = new(8);
	private readonly List<Body> _duelWalls = new(8);
	private Body _oppPointBody;

	private readonly Dictionary<ulong, Entity> _fieldEntity = new(16);
	private const ulong FieldIdBase = 0x800000000000UL;
	private ulong _nextFieldId;
	private bool _fieldsFrozen;
	private Shader _fieldCircleShader = null!, _fieldRuinAuraShader = null!, _fieldGrowthRingShader = null!;
	private QuadMesh _fieldRingQuad = null!, _fieldCoreQuad = null!, _fieldAuraQuad = null!, _fieldSquareQuad = null!, _fieldTimerQuad = null!, _fieldGrowthRingQuad = null!;
	private Texture2D _fieldLightTex = null!;
	private Rid _fieldParticleMeshRid;
	private ParticleProcessMaterial _fieldRuinParticleMat = null!;
	private Curve _fieldParticleCurve = null!;
	private CurveTexture _fieldParticleCurveTex = null!;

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
		_pushChunk = PushDirtyChunk;
		_syncChunk = SyncBackChunk;
		_main = main;
		_opportunityPoint = opportunityPoint;
		_gameplayRoot = gameplayRoot;
		_ecs = Arch.Core.World.Create();
		_rosterSeq = 0;
		_rosterVersion++;
		_rosterCache.Clear();
		_rosterSortScratch.Clear();
		_ballQuery = new QueryDescription().WithAll<BallComp>();
		_deadQuery = new QueryDescription().WithAll<BallComp, DeadComp>();
		_opportunityQuery = new QueryDescription().WithAll<OpportunityComp>();
		_inheritanceQuery = new QueryDescription().WithAll<InheritanceComp>();
		_ruinQuery = new QueryDescription().WithAll<RuinComp>();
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
		InitializeFieldObjects();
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
		_ballCount++;
		ball.Stage = BallStage.World;
		ref BallComp comp = ref _ecs.Get<BallComp>(e);
		EnsureBody(ref comp);
	}

	private void EnsureBody(ref BallComp comp) {
		if (comp.Body.IsValid) return;
		Ball ball = comp.Ball;
		if (ball is null || !ball.IsAlive || ball.Freeze) return;
		Vector2 p = ball.Position;
		Vector2 v = ball.Velocity;
		Body body = _physics.AddCircle(BallRadius, new Vector2D(p.X, p.Y), BodyType.Dynamic, _mat, density: 1f);
		float mass = Mathf.Max(ball.Mass, 0.001f);
		body.SetMass(mass);
		body.Constraints = RigidbodyConstraints.FreezeRotation;
		body.SetLinearVelocity(new Vector2F(v.X, v.Y));
		comp.Body = body;
		comp.SyncedPos = p;
		comp.SyncedVel = v;
		comp.SyncedMass = mass;
		_bodyToBall[body] = ball;
		body.OnCollisionEnter += c => OnBallContact(ball, c.Other);
	}

	private void OnBallContact(Ball owner, Body other) {
		if (owner is null || !owner.IsAlive) return;
		if (_bodyToBall.TryGetValue(other, out var otherBall) && otherBall is not null && otherBall.IsAlive) {
			_contacts.Add((owner, otherBall));
		}
	}

	private void RemoveBody(ref BallComp comp, Ball ball) {
		Body body = comp.Body;
		comp.Body = default;
		comp.SyncedPos = default;
		comp.SyncedVel = default;
		comp.SyncedMass = 0f;
		if (!body.IsValid) return;
		if (_bodyToBall.TryGetValue(body, out var mapped) && ReferenceEquals(mapped, ball)) {
			_bodyToBall.Remove(body);
		}
		body.Destroy();
	}

	private void RemoveBody(Ball ball) {
		if (ball is null) return;
		if (!_ballEntity.TryGetValue(ball, out Entity e)) return;
		ref BallComp comp = ref _ecs.Get<BallComp>(e);
		RemoveBody(ref comp, ball);
	}

	public void NotifyDeath(Ball ball) {
		if (ball is null) return;
		RemoveBody(ball);
		_contacts.RemoveAll(c => ReferenceEquals(c.owner, ball) || ReferenceEquals(c.other, ball));
		if (_ballEntity.TryGetValue(ball, out Entity de) && !_ecs.Has<DeadComp>(de)) {
			_ecs.Add(de, new DeadComp { Remaining = 2f });
		}
		_rosterVersion++;
	}

	// ---------------------------------------------------------------- active roster (derived from ECS)

	/// <summary>球出生完成注册：分配花名册序号（对应原 GlData.活跃武者.Add 的出生顺序）。</summary>
	public void MarkActive(Ball ball) {
		if (ball is null || !_ballEntity.TryGetValue(ball, out Entity e)) return;
		ref BallComp c = ref _ecs.Get<BallComp>(e);
		if (c.RosterOrder != 0) return;
		c.RosterOrder = ++_rosterSeq;
		_rosterVersion++;
	}

	/// <summary>决斗参战球重新登记：移到花名册末尾（对应原 List.Remove + Add，保持各队列顺序稳定）。</summary>
	public void MoveToRosterEnd(Ball ball) {
		if (ball is null || !_ballEntity.TryGetValue(ball, out Entity e)) return;
		ref BallComp c = ref _ecs.Get<BallComp>(e);
		c.RosterOrder = ++_rosterSeq;
		_rosterVersion++;
	}

	public void ClearRoster() {
		_rosterVersion++;
		_rosterCache.Clear();
	}

	/// <summary>使花名册缓存失效（死亡/移除时调用；实际过滤由 IsAlive 与重建完成）。</summary>
	public void ForgetBall(Ball ball) {
		_rosterVersion++;
	}

	/// <summary>把当前存活且已注册（RosterOrder 非 0）的球按花名册顺序复制到 destination（返回数量）。</summary>
	public int CopyActiveBallsTo(List<Ball> destination) {
		destination.Clear();
		if (_rosterCacheVersion != _rosterVersion) {
			_rosterCache.Clear();
			_rosterSortScratch.Clear();
			foreach (ref var chunk in _ecs.Query(in _ballQuery)) {
				Span<BallComp> comps = chunk.GetUsedSpan<BallComp>();
				for (int i = 0; i < comps.Length; i++) {
					BallComp c = comps[i];
					if (c.RosterOrder == 0 || c.Ball is null) continue;
					_rosterSortScratch.Add((c.RosterOrder, c.Ball));
				}
			}
			_rosterSortScratch.Sort(static (a, b) => a.Order.CompareTo(b.Order));
			for (int i = 0; i < _rosterSortScratch.Count; i++) {
				Ball b = _rosterSortScratch[i].Ball;
				if (b is not null && b.IsAlive) _rosterCache.Add(b);
			}
			_rosterCacheVersion = _rosterVersion;
		}
		if (_rosterCache.Count > 0) destination.AddRange(_rosterCache);
		return destination.Count;
	}

	public void QueueDeferred(Action action) {
		if (action is not null) _deferred.Add(action);
	}

	public void DestroyNonFighters(ICollection<Ball> keep) {
		_deadScratch.Clear();
		foreach (ref var chunk in _ecs.Query(in _ballQuery)) {
			Span<BallComp> comps = chunk.GetUsedSpan<BallComp>();
			for (int i = 0; i < comps.Length; i++) {
				Ball ball = comps[i].Ball;
				if (ball is null || ball.Stage != BallStage.World) continue;
				if (keep is not null && keep.Contains(ball)) continue;
				_deadScratch.Add(ball);
			}
		}
		for (int i = 0; i < _deadScratch.Count; i++) {
			Ball ball = _deadScratch[i];
			ball.MarkRemoved();
			GlData.UnregisterBall(ball);
			DestroyBall(ball);
		}
		_deadScratch.Clear();
	}

	private void DestroyBall(Ball ball) {
		if (ball is null) return;
		ball.ReleaseAllTipRids();
		if (_renderCache.TryGetValue(ball, out var rc)) {
			if (rc.NameRid.IsValid) RenderingServer.FreeRid(rc.NameRid);
			if (rc.InfoRid.IsValid) RenderingServer.FreeRid(rc.InfoRid);
			rc.NameRid = default;
			rc.NameParentRid = default;
			rc.InfoRid = default;
			rc.InfoParentRid = default;
			_renderCache.Remove(ball);
		}
		RemoveBody(ball);
		if (_ballEntity.TryGetValue(ball, out Entity e)) {
			_ballEntity.Remove(ball);
			_ecs.Destroy(e);
			_ballCount--;
		}
		_rosterVersion++;
	}

	// ---------------------------------------------------------------- simulation

	private void PushDirty() {
		_ecs.Query<BallComp>(in _ballQuery, _pushChunk);
	}

	private void PushDirtyChunk(Span<BallComp> comps) {
		for (int i = 0; i < comps.Length; i++) {
			ref BallComp c = ref comps[i];
			Ball ball = c.Ball;
			if (ball is null) continue;
			if (!ball.IsAlive || ball.Freeze) {
				RemoveBody(ref c, ball);
				continue;
			}
			ball.PreStepVelocity = ball.Velocity;
			if (!c.Body.IsValid) {
				EnsureBody(ref c);
				continue;
			}
			Vector2 pos = ball.Position;
			if (c.SyncedPos != pos) {
				c.Body.SetPosition(new Vector2D(pos.X, pos.Y));
				c.SyncedPos = pos;
			}
			Vector2 vel = ball.Velocity;
			if (c.SyncedVel != vel) {
				c.Body.SetLinearVelocity(new Vector2F(vel.X, vel.Y));
				c.SyncedVel = vel;
			}
			float mass = Mathf.Max(ball.Mass, 0.001f);
			if (Mathf.Abs(c.SyncedMass - mass) > 0.0001f) {
				c.Body.SetMass(mass);
				c.SyncedMass = mass;
			}
		}
	}

	private void SyncBackFromPhysics() {
		_ecs.Query<BallComp>(in _ballQuery, _syncChunk);
	}

	private void SyncBackChunk(Span<BallComp> comps) {
		for (int i = 0; i < comps.Length; i++) {
			ref BallComp c = ref comps[i];
			Ball ball = c.Ball;
			if (ball is null || !c.Body.IsValid) continue;
			Vector2D p = c.Body.Position;
			Vector2F v = c.Body.LinearVelocity;
			Vector2 pos = new((float)p.X, (float)p.Y);
			Vector2 vel = new((float)v.X, (float)v.Y);
			ball.Position = pos;
			ball.Velocity = vel;
			c.SyncedPos = pos;
			c.SyncedVel = vel;
		}
	}

	public override void _PhysicsProcess(double delta) {
		if (!_initialized) return;
		if (GetTree().Paused) return;
		float dt = (float)delta;
		if (dt <= 0f) return;
		if (ProfEnabled) _swPhys.Restart();
		_accum += dt;
		float maxAccum = FixedStep * 4f;
		if (_accum > maxAccum) _accum = maxAccum;
		if (_accum + 1e-5f < FixedStep) _accum = FixedStep - 1e-5f;
		int steps = 0;
		while (_accum + 1e-5f >= FixedStep && steps < 4) {
			PushDirty();
			ApplyRuinGravity();
			if (!SkipPhysics) _physics.Step(FixedStep);
			SyncBackFromPhysics();
			ProcessContacts();
			_accum -= FixedStep;
			steps++;
		}

		// 属性提示动画推进（与原 Ball._PhysicsProcess 一致）。
		foreach (ref var chunk in _ecs.Query(in _ballQuery)) {
			Span<BallComp> comps = chunk.GetUsedSpan<BallComp>();
			for (int i = 0; i < comps.Length; i++) {
				Ball ball = comps[i].Ball;
				if (ball is not null && ball.HasTips) ball.UpdateTips(dt);
			}
		}

		// 死亡 2 秒后清理（原 FreeAfterDelay）：DeadComp 组件计时，到期收集后销毁。
		_deadScratch.Clear();
		foreach (ref var chunk in _ecs.Query(in _deadQuery)) {
			Span<BallComp> comps = chunk.GetUsedSpan<BallComp>();
			Span<DeadComp> deads = chunk.GetUsedSpan<DeadComp>();
			for (int i = 0; i < deads.Length; i++) {
				ref DeadComp d = ref deads[i];
				d.Remaining -= dt;
				if (d.Remaining <= 0f) _deadScratch.Add(comps[i].Ball);
			}
		}
		for (int i = 0; i < _deadScratch.Count; i++) DestroyBall(_deadScratch[i]);
		_deadScratch.Clear();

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
			_deferredScratch.Clear();
			int n = _deferred.Count;
			for (int i = 0; i < n; i++) _deferredScratch.Add(_deferred[i]);
			_deferred.Clear();
			for (int i = 0; i < n; i++) _deferredScratch[i]?.Invoke();
		}
	}

	private void ProcessContacts() {
		// 处理球-球接触事件（每个 body 自己的 OnCollisionEnter 各触发一次，等价原 Godot BodyEntered）。
		if (_contacts.Count == 0) {
			_contactPairs.Clear();
			return;
		}
		int count = _contacts.Count;
		_contactScratch.Clear();
		for (int i = 0; i < count; i++) _contactScratch.Add(_contacts[i]);
		_contacts.Clear();
		_contactPairs.Clear();
		for (int i = 0; i < count; i++) {
			var (owner, other) = _contactScratch[i];
			if (owner is null || other is null) continue;
			if (!owner.IsAlive || !other.IsAlive) continue;
			// 原 Godot 按 body 逐个 _sync_body_state 并触发 BodyEntered：先回调方自身速度已更新、但仍看到对方碰撞前的旧速度；
			// 后回调方双方都已是碰撞后速度。用 pair 去重决定 who is first，复现“有概率双方都不攻击/仅后回调方秒杀”。
			ulong ia = owner.Id, ib = other.Id;
			bool first = _contactPairs.Add(ia < ib ? (ia, ib) : (ib, ia));
			owner.OnBallEntered(other, first);
		}
		_contactPairs.Clear();
	}

	/// <summary>
	/// 复现原 Godot Area2D 点引力（禁地子 Area2D：gravity_point=true, gravity_point_unit_distance=40,
	/// center=禁地位置, gravity=负值, 圆半径 60 与球 r=19.5 形状重叠 → 球心距 ≤79.5 生效）：
	/// a = (center - pos)/d * (gravity * 1600 / d²) * GravityScale(1 - realm*0.2)。
	/// 原 Ball.GravityScale = 1 - realm*0.2：realm 0..4 向外推、realm 5 无作用、realm 6..10 反向（向内吸）。
	/// 机缘点 gravity_scale = 0，不受影响；仅对球体施力。
	/// </summary>
	private void ApplyRuinGravity() {
		_ruinGravityScratch.Clear();
		foreach (ref var chunk in _ecs.Query(in _ruinQuery)) {
			Span<RuinComp> comps = chunk.GetUsedSpan<RuinComp>();
			for (int i = 0; i < comps.Length; i++) {
				禁地 r = comps[i].Obj;
				if (r is null || r.Removed || r.Depleting || r.Gravity >= 0f) continue;
				_ruinGravityScratch.Add((r.Position, r.Gravity));
			}
		}
		if (_ruinGravityScratch.Count == 0) return;
		const float radiusSq = RuinGravityRadius * RuinGravityRadius;
		int ruinCount = _ruinGravityScratch.Count;
		foreach (ref var chunk in _ecs.Query(in _ballQuery)) {
			Span<BallComp> comps = chunk.GetUsedSpan<BallComp>();
			for (int i = 0; i < comps.Length; i++) {
				ref BallComp c = ref comps[i];
				if (!c.Body.IsValid) continue;
				Ball ball = c.Ball;
				if (ball is null || !ball.IsAlive) continue;
				float gs = 1f - (int)ball.境界 * 0.2f;
				if (gs == 0f) continue;
				Vector2 p = ball.Position;
				float ax = 0f, ay = 0f;
				for (int ri = 0; ri < ruinCount; ri++) {
					var (rpos, rg) = _ruinGravityScratch[ri];
					float dx = rpos.X - p.X;
					float dy = rpos.Y - p.Y;
					float d2 = dx * dx + dy * dy;
					if (d2 > radiusSq || d2 <= 1e-6f) continue;
					float s = rg * RuinGravityUnitDistSq / d2 * gs;
					float inv = 1f / Mathf.Sqrt(d2);
					ax += dx * s * inv;
					ay += dy * s * inv;
				}
				if (ax != 0f || ay != 0f) {
					float m = Mathf.Max(ball.Mass, 0.001f);
					c.Body.ApplyForce(new Vector2F(ax * m, ay * m));
				}
			}
		}
		_ruinGravityScratch.Clear();
	}

	private void DetectStationaryInteractions() {
		if (_main is null || !GodotObject.IsInstanceValid(_main)) return;
		if (_ballCount == 0) return;
		// 收集世界阶段的球（ECS Chunk 批量遍历），事件回调在查询外执行以避免结构变更。
		_ballScratch.Clear();
		foreach (ref var chunk in _ecs.Query(in _ballQuery)) {
			Span<BallComp> comps = chunk.GetUsedSpan<BallComp>();
			for (int i = 0; i < comps.Length; i++) {
				Ball ball = comps[i].Ball;
				if (ball is not null && ball.IsAlive && ball.Stage == BallStage.World) _ballScratch.Add(ball);
			}
		}
		int ballCount = _ballScratch.Count;
		if (ballCount == 0) return;
		const float reach = 26f + BallRadius;
		float reach2 = reach * reach;
		foreach (ref var chunk in _ecs.Query(in _opportunityQuery)) {
			Span<OpportunityComp> comps = chunk.GetUsedSpan<OpportunityComp>();
			for (int oi = 0; oi < comps.Length; oi++) {
				机缘 opp = comps[oi].Obj;
				if (opp is null || opp.Picked) continue;
				Vector2 op = opp.Position;
				for (int bi = 0; bi < ballCount; bi++) {
					Ball ball = _ballScratch[bi];
					if (ball.Position.DistanceSquaredTo(op) <= reach2) opp.OnBallEntered(ball);
				}
			}
		}
		foreach (ref var chunk in _ecs.Query(in _inheritanceQuery)) {
			Span<InheritanceComp> comps = chunk.GetUsedSpan<InheritanceComp>();
			for (int ii = 0; ii < comps.Length; ii++) {
				传承 inherit = comps[ii].Obj;
				if (inherit is null || inherit.Removed || inherit.Depleting) continue;
				Vector2 cp = inherit.Position;
				for (int bi = 0; bi < ballCount; bi++) {
					Ball ball = _ballScratch[bi];
					if (CircleIntersectsRect(ball.Position, cp, 10f, 10f)) inherit.OnBallEntered(ball);
				}
			}
		}
		foreach (ref var chunk in _ecs.Query(in _ruinQuery)) {
			Span<RuinComp> comps = chunk.GetUsedSpan<RuinComp>();
			for (int ri = 0; ri < comps.Length; ri++) {
				禁地 ruin = comps[ri].Obj;
				if (ruin is null || ruin.Removed || ruin.Depleting) continue;
				Vector2 cp = ruin.Position;
				for (int bi = 0; bi < ballCount; bi++) {
					Ball ball = _ballScratch[bi];
					if (CircleIntersectsRect(ball.Position, cp, 10f, 10f)) ruin.OnBallEntered(ball);
				}
			}
		}
		_ballScratch.Clear();
	}

	private static bool CircleIntersectsRect(Vector2 center, Vector2 rectCenter, float halfW, float halfH) {
		float dx = Mathf.Max(Mathf.Abs(center.X - rectCenter.X) - halfW, 0f);
		float dy = Mathf.Max(Mathf.Abs(center.Y - rectCenter.Y) - halfH, 0f);
		return dx * dx + dy * dy <= BallRadius * BallRadius;
	}

	// ---------------------------------------------------------------- rendering

	private void InitializeRendering() {
		_nextTextOrder = 0;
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

		// 旧 scenes/ball.tscn 的有效层级（根 5 + 相对 z）：Glow 3 < 修为 4 / 境界+年龄 4 < Body 5 < 提示条 6 < 名字 15 < 徽章 16。
		// 每层独立 CanvasItem + 固定唯一 drawIndex，避免同父同 z/index 时引擎不稳定排序造成层级跳变。
		g.GlowRid = CreateCanvasRid(parentCanvasRid, g.GlowMat.GetRid(), 3, 100);
		g.CultRid = CreateCanvasRid(parentCanvasRid, g.CultMat.GetRid(), 4, 110);
		g.InfoRid = CreateCanvasRid(parentCanvasRid, default, 4, 120);
		g.BodyRid = CreateCanvasRid(parentCanvasRid, g.BodyMat.GetRid(), 5, 130);
		g.TipRid = CreateCanvasRid(parentCanvasRid, default, 6, 140);
		g.NameRid = CreateCanvasRid(parentCanvasRid, default, 15, 150);
		g.BadgeRid = CreateCanvasRid(parentCanvasRid, default, 16, 160);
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

	private static Rid CreateCanvasRid(Rid parentCanvasRid, Rid materialRid, int zIndex, int drawIndex) {
		Rid rid = RenderingServer.CanvasItemCreate();
		RenderingServer.CanvasItemSetParent(rid, parentCanvasRid);
		RenderingServer.CanvasItemSetInterpolated(rid, false);
		RenderingServer.CanvasItemSetZIndex(rid, zIndex);
		RenderingServer.CanvasItemSetDrawIndex(rid, drawIndex);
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


	// ---------------------------------------------------------------- field objects (机缘 / 传承 / 禁地)
	// 无节点场景物件：数据类（机缘/传承/禁地）在宿主列表里，视觉/粒子全部由 RenderingServer 直接绘制。

	private ulong AllocateFieldId() => FieldIdBase | (++_nextFieldId) | 1UL;
	private int _nextFieldDrawIndex = 1000;
	private int AllocateFieldDrawIndex() {
		int v = _nextFieldDrawIndex;
		_nextFieldDrawIndex += 10;
		return v;
	}

	/// <summary>创建共享的着色器/网格/纹理/粒子资源；仅供 Initialize 调用一次。</summary>
	private void InitializeFieldObjects() {
		_nextFieldDrawIndex = 1000;
		Shader? circle = GD.Load<Shader>("res://assets/circle.gdshader");
		_fieldCircleShader = circle ?? new Shader { Code = CircleShaderCode };
		Shader? aura = GD.Load<Shader>("res://assets/ruin_aura.gdshader");
		_fieldRuinAuraShader = aura ?? new Shader { Code = RuinAuraShaderCode };
		Shader? growth = GD.Load<Shader>("res://assets/growth_ring.gdshader");
		_fieldGrowthRingShader = growth ?? new Shader { Code = GrowthRingShaderCode };

		_fieldRingQuad = new QuadMesh { Size = new Vector2(46f, 46f) };
		_fieldCoreQuad = new QuadMesh { Size = new Vector2(22f, 22f) };
		_fieldAuraQuad = new QuadMesh { Size = new Vector2(132f, 132f) };
		_fieldSquareQuad = new QuadMesh { Size = new Vector2(20f, 20f) };
		_fieldTimerQuad = new QuadMesh { Size = new Vector2(40f, 40f) };
		_fieldGrowthRingQuad = new QuadMesh { Size = new Vector2(58f, 58f) };
		_fieldLightTex = GD.Load<Texture2D>("res://assets/2d_circle_light.png");

		_fieldParticleCurve = new Curve();
		_fieldParticleCurve.AddPoint(new Vector2(0f, 0f), 0f, 0f);
		_fieldParticleCurve.AddPoint(new Vector2(1f, 1f), 0f, 0f);
		_fieldParticleCurveTex = new CurveTexture { Curve = _fieldParticleCurve };
		_fieldRuinParticleMat = new ParticleProcessMaterial {
			ParticleFlagDisableZ = true,
			EmissionShape = ParticleProcessMaterial.EmissionShapeEnum.Ring,
			EmissionRingAxis = new Vector3(0f, 0f, 1f),
			EmissionRingHeight = 40f,
			EmissionRingRadius = 40f,
			EmissionRingInnerRadius = 20f,
			EmissionRingConeAngle = 90f,
			OrbitVelocityMin = 0.15f,
			OrbitVelocityMax = 0.5f,
			OrbitVelocityCurve = _fieldParticleCurveTex,
			Gravity = Vector3.Zero,
			RadialAccelMin = -120f,
			RadialAccelMax = -120f,
			RadialAccelCurve = _fieldParticleCurveTex,
			ScaleMin = 0.035f,
			ScaleMax = 0.075f
		};

		// 2D 粒子渲染网格：与 GPUParticles2D 在 256×256 纹理下的默认网格一致（±128、UV、6 索引、2D 顶点）
		_fieldParticleMeshRid = RenderingServer.MeshCreate();
		var arr = new Godot.Collections.Array();
		arr.Resize((int)RenderingServer.ArrayType.Max);
		arr[(int)RenderingServer.ArrayType.Vertex] = new[] { new Vector2(-128f, -128f), new Vector2(128f, -128f), new Vector2(128f, 128f), new Vector2(-128f, 128f) };
		arr[(int)RenderingServer.ArrayType.TexUV] = new[] { new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f) };
		arr[(int)RenderingServer.ArrayType.Index] = new[] { 0, 1, 2, 0, 2, 3 };
		RenderingServer.MeshAddSurfaceFromArrays(_fieldParticleMeshRid, RenderingServer.PrimitiveType.Triangles, arr, null, null, RenderingServer.ArrayFormat.FlagUse2DVertices);
	}

	private static Rid CreateFieldCanvas(Rid parent, int zIndex, int drawIndex, Rid materialRid) {
		Rid rid = RenderingServer.CanvasItemCreate();
		RenderingServer.CanvasItemSetParent(rid, parent);
		RenderingServer.CanvasItemSetInterpolated(rid, false);
		RenderingServer.CanvasItemSetZIndex(rid, zIndex);
		RenderingServer.CanvasItemSetDrawIndex(rid, drawIndex);
		if (materialRid.IsValid) RenderingServer.CanvasItemSetMaterial(rid, materialRid);
		RenderingServer.CanvasItemSetVisible(rid, true);
		return rid;
	}

	private ShaderMaterial CreateCircleFieldMat(float outer, float inner, float blur, float fill) {
		var mat = new ShaderMaterial { Shader = _fieldCircleShader };
		mat.SetShaderParameter("outer_radius", outer);
		mat.SetShaderParameter("inner_radius", inner);
		mat.SetShaderParameter("turn", 0f);
		mat.SetShaderParameter("blur", blur);
		mat.SetShaderParameter("fill_ratio", fill);
		return mat;
	}

	private ShaderMaterial CreateAuraFieldMat(float mature, float growth, Color warm) {
		var mat = new ShaderMaterial { Shader = _fieldRuinAuraShader };
		mat.SetShaderParameter("mature", mature);
		mat.SetShaderParameter("growth", growth);
		mat.SetShaderParameter("warm_tint", warm);
		mat.SetShaderParameter("cold_tint", 禁地.RuinAccent);
		mat.SetShaderParameter("intensity", 1f);
		return mat;
	}

	private ShaderMaterial CreateGrowthRingFieldMat() {
		var mat = new ShaderMaterial { Shader = _fieldGrowthRingShader };
		mat.SetShaderParameter("progress", 0f);
		mat.SetShaderParameter("flash_slot", -1f);
		mat.SetShaderParameter("flash_pulse", 0f);
		return mat;
	}

	private FieldVisual CreateOpportunityVisual() {
		var v = new FieldVisual();
		Rid parent = GetCanvasItem();
		v.RingMat = CreateCircleFieldMat(0.72f, 0.9f, 0.04f, 1f);
		v.CoreMat = CreateCircleFieldMat(0f, 0.62f, 0.18f, 1f);
		int baseIndex = AllocateFieldDrawIndex();
		v.RingRid = CreateFieldCanvas(parent, 0, baseIndex, v.RingMat.GetRid());
		v.CoreRid = CreateFieldCanvas(parent, 0, baseIndex + 1, v.CoreMat.GetRid());
		return v;
	}

	private FieldVisual CreateInheritanceVisual(传承 b) {
		var v = new FieldVisual();
		Rid parent = GetCanvasItem();
		v.AuraMat = CreateAuraFieldMat(0f, 0f, b.FactionModulate);
		v.TimerMat = CreateCircleFieldMat(0.8f, 0.92f, 0.05f, b.计时进度 / 100f);
		int baseIndex = AllocateFieldDrawIndex();
		v.AuraRid = CreateFieldCanvas(parent, -1, baseIndex, v.AuraMat.GetRid());
		v.SquareRid = CreateFieldCanvas(parent, -1, baseIndex + 1, default);
		v.TimerRid = CreateFieldCanvas(parent, -1, baseIndex + 2, v.TimerMat.GetRid());
		v.LastTimerValue = b.计时进度;
		return v;
	}

	private FieldVisual CreateRuinVisual(禁地 b) {
		var v = new FieldVisual();
		Rid parent = GetCanvasItem();
		v.AuraMat = CreateAuraFieldMat(1f, 0f, b.FactionModulate);
		v.TimerMat = CreateCircleFieldMat(0.8f, 0.92f, 0.05f, 0f);
		v.GrowthRingMat = CreateGrowthRingFieldMat();
		int baseIndex = AllocateFieldDrawIndex();
		v.AuraRid = CreateFieldCanvas(parent, -1, baseIndex, v.AuraMat.GetRid());
		v.SquareRid = CreateFieldCanvas(parent, -1, baseIndex + 1, default);
		v.TimerRid = CreateFieldCanvas(parent, -1, baseIndex + 2, v.TimerMat.GetRid());
		v.GrowthRingRid = CreateFieldCanvas(parent, -1, baseIndex + 3, v.GrowthRingMat.GetRid());
		v.ParticleLayerRid = CreateFieldCanvas(parent, -1, baseIndex + 4, default);

		if (_fieldParticleMeshRid.IsValid) {
			Rid p = RenderingServer.ParticlesCreate();
			RenderingServer.ParticlesSetMode(p, RenderingServer.ParticlesMode.Mode2D);
			RenderingServer.ParticlesSetDrawPasses(p, 1);
			RenderingServer.ParticlesSetDrawPassMesh(p, 0, _fieldParticleMeshRid);
			RenderingServer.ParticlesSetProcessMaterial(p, _fieldRuinParticleMat.GetRid());
			RenderingServer.ParticlesSetAmount(p, b.ParticlesAmount);
			RenderingServer.ParticlesSetEmitting(p, false);
			RenderingServer.ParticlesSetSpeedScale(p, 1.0);
			RenderingServer.ParticlesSetLifetime(p, 1.0);
			RenderingServer.ParticlesSetFixedFps(p, 30);
			RenderingServer.ParticlesSetInterpolate(p, true);
			RenderingServer.ParticlesSetFractionalDelta(p, true);
			RenderingServer.ParticlesSetPreProcessTime(p, 0.0);
			RenderingServer.ParticlesSetExplosivenessRatio(p, 0f);
			RenderingServer.ParticlesSetRandomnessRatio(p, 0f);
			RenderingServer.ParticlesSetUseLocalCoordinates(p, false);
			RenderingServer.ParticlesSetOneShot(p, false);
			RenderingServer.ParticlesSetDrawOrder(p, RenderingServer.ParticlesDrawOrder.Lifetime);
			v.ParticleRid = p;
			v.LastEmitting = false;
			v.LastAmount = b.ParticlesAmount;
		}
		return v;
	}

	public bool IsFieldWorldValid() => _initialized;

	public void SpawnOpportunity(Vector2 pos, double 灵机, double 慧根, double 续命, double 凝脉, double 攻击, bool isPercent) {
		if (!_initialized) return;
		var obj = new 机缘 { Id = AllocateFieldId(), Position = pos };
		obj.Setup(灵机, 慧根, 续命, 凝脉, 攻击, isPercent);
		obj.Visual = CreateOpportunityVisual();
		Entity e = _ecs.Create(new OpportunityComp { Obj = obj });
		_fieldEntity[obj.Id] = e;
	}

	public void SpawnInheritance(Vector2 pos, string 名字, string 身份, 设定.属性值 属性, double Duration) {
		if (!_initialized) return;
		QueueDeferred(() => {
			if (!_initialized) return;
			var obj = new 传承 {
				Id = AllocateFieldId(), Position = pos, 名字 = 名字, 身份 = 身份, 属性 = 属性, Duration = Duration
			};
			obj.Init();
			if (obj.Removed) return;
			obj.Visual = CreateInheritanceVisual(obj);
			Entity e = _ecs.Create(new InheritanceComp { Obj = obj });
			_fieldEntity[obj.Id] = e;
		});
	}

	public void SpawnRuin(Vector2 pos, string 名字, 设定.属性值 属性) {
		if (!_initialized) return;
		var obj = new 禁地 { Id = AllocateFieldId(), Position = pos, 名字 = 名字, 属性 = 属性 };
		obj.Init();
		obj.Visual = CreateRuinVisual(obj);
		Entity e = _ecs.Create(new RuinComp { Obj = obj });
		_fieldEntity[obj.Id] = e;
	}

	private static bool IsFieldTarget(bool hasAnnouncement, IReadOnlyList<AnnouncementSubjectSnapshot> subjects, ulong id) {
		if (!hasAnnouncement || subjects is null) return false;
		for (int j = 0; j < subjects.Count; j++) {
			if (subjects[j].IsBuilding && subjects[j].InstanceId == id) return true;
		}
		return false;
	}

	public void SetFieldAnnouncementDim(bool hasAnnouncement, IReadOnlyList<AnnouncementSubjectSnapshot> subjects) {
		foreach (ref var chunk in _ecs.Query(in _opportunityQuery)) {
			Span<OpportunityComp> comps = chunk.GetUsedSpan<OpportunityComp>();
			for (int i = 0; i < comps.Length; i++) comps[i].Obj?.SetAnnouncementDim(hasAnnouncement);
		}
		foreach (ref var chunk in _ecs.Query(in _inheritanceQuery)) {
			Span<InheritanceComp> comps = chunk.GetUsedSpan<InheritanceComp>();
			for (int i = 0; i < comps.Length; i++) {
				传承 obj = comps[i].Obj;
				if (obj is null) continue;
				obj.SetAnnouncementDim(hasAnnouncement && !IsFieldTarget(hasAnnouncement, subjects, obj.Id));
			}
		}
		foreach (ref var chunk in _ecs.Query(in _ruinQuery)) {
			Span<RuinComp> comps = chunk.GetUsedSpan<RuinComp>();
			for (int i = 0; i < comps.Length; i++) {
				禁地 obj = comps[i].Obj;
				if (obj is null) continue;
				obj.SetAnnouncementDim(hasAnnouncement && !IsFieldTarget(hasAnnouncement, subjects, obj.Id));
			}
		}
	}

	public bool TryGetFieldPosition(ulong id, out Vector2 pos, out bool alive) {
		if (id != 0 && _fieldEntity.TryGetValue(id, out Entity e) && _ecs.IsAlive(e)) {
			if (_ecs.Has<OpportunityComp>(e)) {
				机缘 opp = _ecs.Get<OpportunityComp>(e).Obj;
				if (opp is not null && !opp.Picked) { pos = opp.Position; alive = true; return true; }
			} else if (_ecs.Has<InheritanceComp>(e)) {
				传承 inh = _ecs.Get<InheritanceComp>(e).Obj;
				if (inh is not null && !inh.Removed) { pos = inh.Position; alive = true; return true; }
			} else if (_ecs.Has<RuinComp>(e)) {
				禁地 ruin = _ecs.Get<RuinComp>(e).Obj;
				if (ruin is not null && !ruin.Removed) { pos = ruin.Position; alive = true; return true; }
			}
		}
		pos = default;
		alive = false;
		return false;
	}

	public void ClearFieldObjects() {
		_fieldRemoveScratch.Clear();
		foreach (ref var chunk in _ecs.Query(in _opportunityQuery)) {
			Span<OpportunityComp> comps = chunk.GetUsedSpan<OpportunityComp>();
			for (int i = 0; i < comps.Length; i++) {
				comps[i].Obj?.Visual?.Dispose();
				if (comps[i].Obj is not null) comps[i].Obj.Visual = null;
				_fieldRemoveScratch.Add(chunk.Entities[i]);
			}
		}
		foreach (ref var chunk in _ecs.Query(in _inheritanceQuery)) {
			Span<InheritanceComp> comps = chunk.GetUsedSpan<InheritanceComp>();
			for (int i = 0; i < comps.Length; i++) {
				comps[i].Obj?.Visual?.Dispose();
				if (comps[i].Obj is not null) comps[i].Obj.Visual = null;
				_fieldRemoveScratch.Add(chunk.Entities[i]);
			}
		}
		foreach (ref var chunk in _ecs.Query(in _ruinQuery)) {
			Span<RuinComp> comps = chunk.GetUsedSpan<RuinComp>();
			for (int i = 0; i < comps.Length; i++) {
				comps[i].Obj?.Visual?.Dispose();
				if (comps[i].Obj is not null) comps[i].Obj.Visual = null;
				_fieldRemoveScratch.Add(chunk.Entities[i]);
			}
		}
		for (int i = 0; i < _fieldRemoveScratch.Count; i++) _ecs.Destroy(_fieldRemoveScratch[i]);
		_fieldRemoveScratch.Clear();
		_fieldEntity.Clear();
	}

	/// <summary>每帧推进场景物件状态并清理已拾取/消失的对象（渲染帧调用，暂停时只做清理）。</summary>
	private void UpdateFieldObjects(float dt) {
		_fieldsFrozen = GetTree().Paused || (_main?.地图 is not null && GodotObject.IsInstanceValid(_main.地图) && (_main.地图.ProcessMode == ProcessModeEnum.Disabled || !_main.地图.CanProcess()));
		if (!_fieldsFrozen) {
			foreach (ref var chunk in _ecs.Query(in _opportunityQuery)) {
				Span<OpportunityComp> comps = chunk.GetUsedSpan<OpportunityComp>();
				for (int i = 0; i < comps.Length; i++) comps[i].Obj?.Tick(dt);
			}
			foreach (ref var chunk in _ecs.Query(in _inheritanceQuery)) {
				Span<InheritanceComp> comps = chunk.GetUsedSpan<InheritanceComp>();
				for (int i = 0; i < comps.Length; i++) comps[i].Obj?.Tick(dt);
			}
			foreach (ref var chunk in _ecs.Query(in _ruinQuery)) {
				Span<RuinComp> comps = chunk.GetUsedSpan<RuinComp>();
				for (int i = 0; i < comps.Length; i++) comps[i].Obj?.Tick(dt);
			}
		}
		// 清理已拾取/消失的场景物件（先收集，查询外销毁实体并释放视觉 RID）。
		_fieldRemoveScratch.Clear();
		foreach (ref var chunk in _ecs.Query(in _opportunityQuery)) {
			Span<OpportunityComp> comps = chunk.GetUsedSpan<OpportunityComp>();
			for (int i = 0; i < comps.Length; i++) {
				if (comps[i].Obj is null || comps[i].Obj.Picked) _fieldRemoveScratch.Add(chunk.Entities[i]);
			}
		}
		if (_fieldRemoveScratch.Count > 0) DestroyFieldEntities(_fieldRemoveScratch);
		_fieldRemoveScratch.Clear();
		foreach (ref var chunk in _ecs.Query(in _inheritanceQuery)) {
			Span<InheritanceComp> comps = chunk.GetUsedSpan<InheritanceComp>();
			for (int i = 0; i < comps.Length; i++) {
				if (comps[i].Obj is null || comps[i].Obj.Removed || comps[i].Obj.Depleting) _fieldRemoveScratch.Add(chunk.Entities[i]);
			}
		}
		if (_fieldRemoveScratch.Count > 0) DestroyFieldEntities(_fieldRemoveScratch);
		_fieldRemoveScratch.Clear();
		foreach (ref var chunk in _ecs.Query(in _ruinQuery)) {
			Span<RuinComp> comps = chunk.GetUsedSpan<RuinComp>();
			for (int i = 0; i < comps.Length; i++) {
				if (comps[i].Obj is null || comps[i].Obj.Removed || comps[i].Obj.Depleting) _fieldRemoveScratch.Add(chunk.Entities[i]);
			}
		}
		if (_fieldRemoveScratch.Count > 0) DestroyFieldEntities(_fieldRemoveScratch);
		_fieldRemoveScratch.Clear();
	}

	private void DestroyFieldEntities(List<Entity> entities) {
		for (int i = 0; i < entities.Count; i++) {
			Entity e = entities[i];
			if (!_ecs.IsAlive(e)) continue;
			ulong id = 0;
			if (_ecs.Has<OpportunityComp>(e)) { var o = _ecs.Get<OpportunityComp>(e).Obj; id = o?.Id ?? 0; o?.Visual?.Dispose(); if (o is not null) o.Visual = null; }
			else if (_ecs.Has<InheritanceComp>(e)) { var o = _ecs.Get<InheritanceComp>(e).Obj; id = o?.Id ?? 0; o?.Visual?.Dispose(); if (o is not null) o.Visual = null; }
			else if (_ecs.Has<RuinComp>(e)) { var o = _ecs.Get<RuinComp>(e).Obj; id = o?.Id ?? 0; o?.Visual?.Dispose(); if (o is not null) o.Visual = null; }
			if (id != 0) _fieldEntity.Remove(id);
			_ecs.Destroy(e);
		}
	}

	/// <summary>每帧经 RenderingServer 绘制机缘/传承/禁地（每层 Clear + AddMesh；粒子的 CanvasItemAddParticles/状态同步）。</summary>
	private void RenderFieldObjects() {
		if (_main is null || !GodotObject.IsInstanceValid(_main)) return;
		bool rootValid = _gameplayRoot is not null && GodotObject.IsInstanceValid(_gameplayRoot);
		bool rootVisible = rootValid && _gameplayRoot.Visible;
		float rootAlpha = rootValid ? _gameplayRoot.Modulate.A : 1f;
		bool baseVisible = rootVisible && rootAlpha > 0.0001f;
		bool frozen = _fieldsFrozen;

		// 机缘（z=0，在墙之上）
		foreach (ref var chunk in _ecs.Query(in _opportunityQuery)) {
			Span<OpportunityComp> comps = chunk.GetUsedSpan<OpportunityComp>();
			for (int i = 0; i < comps.Length; i++) {
				机缘 b = comps[i].Obj;
				if (b is null || b.Picked) continue;
				FieldVisual v = b.Visual;
				if (v is null) continue;
				Color ringMod, coreMod;
				if (b.百分比) {
					Color rb = OpportunityZone.RainbowColor(b.Time);
					Color tint = b.AnnouncementDimmed
						? new Color(rb.R * 0.62f, rb.G * 0.64f, rb.B * 0.70f, 1f)
						: rb;
					ringMod = new Color(tint.R, tint.G, tint.B, 0.95f);
					coreMod = new Color(tint.R, tint.G, tint.B, 1f);
				} else if (b.AnnouncementDimmed) {
					Color dimColor = 机缘.AnnouncementDimColor;
					ringMod = new Color(dimColor.R, dimColor.G, dimColor.B, dimColor.A * 0.92f);
					coreMod = dimColor;
				} else {
					ringMod = new Color(1f, 1f, 1f, 0.92f);
					coreMod = Colors.White;
				}
				ringMod.A *= rootAlpha;
				coreMod.A *= rootAlpha;
				RenderingServer.CanvasItemClear(v.RingRid);
				RenderingServer.CanvasItemClear(v.CoreRid);
				if (baseVisible) {
					if (_fieldRingQuad is not null && v.RingMat is not null)
						RenderingServer.CanvasItemAddMesh(v.RingRid, _fieldRingQuad.GetRid(), new Transform2D(b.Time * 0.8f, b.Position), ringMod, default);
					if (_fieldCoreQuad is not null && v.CoreMat is not null)
						RenderingServer.CanvasItemAddMesh(v.CoreRid, _fieldCoreQuad.GetRid(), new Transform2D(0f, b.Position), coreMod, default);
				}
			}
		}

		// 传承（z=-1，在墙之下）
		foreach (ref var chunk in _ecs.Query(in _inheritanceQuery)) {
			Span<InheritanceComp> comps = chunk.GetUsedSpan<InheritanceComp>();
			for (int i = 0; i < comps.Length; i++) {
				传承 b = comps[i].Obj;
				if (b is null || b.Removed || b.Depleting) continue;
				FieldVisual v = b.Visual;
				if (v is null) continue;
				Color baseMod = b.BaseModulate;
				Color fade = b.AnnouncementDimmed
					? new Color(baseMod.R * 0.62f, baseMod.G * 0.64f, baseMod.B * 0.70f, baseMod.A * 0.82f)
					: baseMod;
				fade.A *= rootAlpha;

				int timer = b.计时进度;
				if (v.TimerMat is not null && timer != v.LastTimerValue) {
					v.LastTimerValue = timer;
					v.TimerMat.SetShaderParameter("fill_ratio", timer / 100f);
				}
				Color tint = b.FactionModulate.Lightened(0.08f);
				float fill = timer / 100f;
				float alpha = 0.78f + 0.22f * (1f - fill);
				Color timerMod = new Color(tint.R * fade.R, tint.G * fade.G, tint.B * fade.B, alpha * fade.A);

				RenderingServer.CanvasItemClear(v.AuraRid);
				RenderingServer.CanvasItemClear(v.SquareRid);
				RenderingServer.CanvasItemClear(v.TimerRid);
				if (baseVisible) {
					if (_fieldAuraQuad is not null && v.AuraMat is not null)
						RenderingServer.CanvasItemAddMesh(v.AuraRid, _fieldAuraQuad.GetRid(), new Transform2D(0f, b.Position), fade, default);
					if (_fieldSquareQuad is not null)
						RenderingServer.CanvasItemAddMesh(v.SquareRid, _fieldSquareQuad.GetRid(), new Transform2D(0f, b.Position), fade, default);
					if (_fieldTimerQuad is not null && v.TimerMat is not null)
						RenderingServer.CanvasItemAddMesh(v.TimerRid, _fieldTimerQuad.GetRid(), new Transform2D(0f, b.Position), timerMod, default);
				}
			}
		}

		// 禁地（z=-1，在墙之下；含成长进度环与 RS 粒子）
		foreach (ref var chunk in _ecs.Query(in _ruinQuery)) {
			Span<RuinComp> comps = chunk.GetUsedSpan<RuinComp>();
			for (int i = 0; i < comps.Length; i++) {
				禁地 b = comps[i].Obj;
				if (b is null || b.Removed || b.Depleting) continue;
				FieldVisual v = b.Visual;
				if (v is null) continue;
				Color baseMod = b.BaseModulate;
				Color fade = b.AnnouncementDimmed
					? new Color(baseMod.R * 0.62f, baseMod.G * 0.64f, baseMod.B * 0.70f, baseMod.A * 0.82f)
					: baseMod;
				fade.A *= rootAlpha;

				float growthProgress = b.GrowthProgress;
				if (v.AuraMat is not null && growthProgress != v.LastGrowthValue) {
					v.LastGrowthValue = growthProgress;
					v.AuraMat.SetShaderParameter("growth", growthProgress);
					if (v.GrowthRingMat is not null) v.GrowthRingMat.SetShaderParameter("progress", growthProgress);
				}

				Color squareMod = new Color(fade.R, fade.G, fade.B, fade.A * b.SquareAlpha);
				Color timerMod = new Color(禁地.RuinAccent.R * fade.R, 禁地.RuinAccent.G * fade.G, 禁地.RuinAccent.B * fade.B, 0.82f * fade.A);

				RenderingServer.CanvasItemClear(v.AuraRid);
				RenderingServer.CanvasItemClear(v.SquareRid);
				RenderingServer.CanvasItemClear(v.TimerRid);
				RenderingServer.CanvasItemClear(v.GrowthRingRid);
				RenderingServer.CanvasItemClear(v.ParticleLayerRid);

				if (v.ParticleRid.IsValid) {
					if (b.ParticlesEmitting != v.LastEmitting) {
						v.LastEmitting = b.ParticlesEmitting;
						RenderingServer.ParticlesSetEmitting(v.ParticleRid, b.ParticlesEmitting);
					}
					if (b.ParticlesAmount != v.LastAmount) {
						v.LastAmount = b.ParticlesAmount;
						RenderingServer.ParticlesSetAmount(v.ParticleRid, b.ParticlesAmount);
					}
					if (!v.HasLastPosition || v.LastPosition != b.Position) {
						v.HasLastPosition = true;
						v.LastPosition = b.Position;
						RenderingServer.ParticlesSetEmissionTransform(v.ParticleRid,
							new Transform3D(new Basis(Vector3.Right, Vector3.Up, Vector3.Back), new Vector3(b.Position.X, b.Position.Y, 0f)));
					}
					RenderingServer.ParticlesSetSpeedScale(v.ParticleRid, frozen ? 0.0 : 1.0);
					if (baseVisible && _fieldLightTex is not null) {
						RenderingServer.CanvasItemSetModulate(v.ParticleLayerRid, fade);
						RenderingServer.CanvasItemAddParticles(v.ParticleLayerRid, v.ParticleRid, _fieldLightTex.GetRid());
					}
				}

				if (baseVisible) {
					if (_fieldAuraQuad is not null && v.AuraMat is not null)
						RenderingServer.CanvasItemAddMesh(v.AuraRid, _fieldAuraQuad.GetRid(), new Transform2D(0f, b.Position), fade, default);
					if (_fieldSquareQuad is not null)
						RenderingServer.CanvasItemAddMesh(v.SquareRid, _fieldSquareQuad.GetRid(), new Transform2D(0f, b.Position), squareMod, default);
					if (_fieldTimerQuad is not null && v.TimerMat is not null)
						RenderingServer.CanvasItemAddMesh(v.TimerRid, _fieldTimerQuad.GetRid(), new Transform2D(0f, b.Position), timerMod, default);
					if (_fieldGrowthRingQuad is not null && v.GrowthRingMat is not null) {
						int growth = b.Growth;
						if (growth != v.LastFlashGrowth) {
							v.LastFlashGrowth = growth;
							v.GrowthRingMat.SetShaderParameter("flash_slot", (float)(growth - 1));
						}
						float pulse = b.GrowthFlashPulse;
						if (pulse != v.LastFlashPulse) {
							v.LastFlashPulse = pulse;
							v.GrowthRingMat.SetShaderParameter("flash_pulse", pulse);
						}
						RenderingServer.CanvasItemAddMesh(v.GrowthRingRid, _fieldGrowthRingQuad.GetRid(), new Transform2D(0f, b.Position), fade, default);
					}
				}
			}
		}
	}

	private const string RuinAuraShaderCode = """
shader_type canvas_item;
render_mode unshaded, blend_add;

uniform vec4 warm_tint : source_color = vec4(1.0, 0.87, 0.52, 1.0);
uniform vec4 cold_tint : source_color = vec4(0.62, 0.78, 1.0, 1.0);
uniform float mature : hint_range(0.0, 1.0) = 0.0;
uniform float growth : hint_range(0.0, 1.0) = 0.0;
uniform float intensity : hint_range(0.0, 2.0) = 1.0;

void fragment() {
	vec2 p = UV * 2.0 - 1.0;
	float r = length(p);
	float ang = atan(p.y, p.x);
	float t = TIME;
	float mask = 1.0 - smoothstep(0.86, 1.0, r);

	float pulse = 0.86 + 0.14 * sin(t * mix(2.2, 4.6, mature) + r * 6.0);
	float halo = exp(-pow((r - 0.55) / 0.24, 2.0));
	float spokes = 0.5 + 0.5 * sin(ang * mix(8.0, 16.0, mature) + t * mix(0.7, 1.9, mature));
	float band_r = mix(0.66, 0.56, mature);
	float rune_band = smoothstep(0.06, 0.0, abs(r - band_r)) * smoothstep(0.55, 0.85, spokes);
	float inner = smoothstep(0.40, 0.0, abs(r - 0.34)) * (0.5 + 0.5 * sin(ang * 6.0 - t * 1.6));
	float vortex = pow(max(1.0 - r, 0.0), 1.8)
		* smoothstep(0.2, 0.8, 0.5 + 0.5 * sin(ang * 3.0 + t * 1.4 + r * 8.0));

	vec3 col = mix(warm_tint.rgb, cold_tint.rgb, mature);
	col = mix(col, cold_tint.rgb * 1.15 + warm_tint.rgb * 0.10, growth * 0.35);

	float a = halo * 0.30
		+ rune_band * mix(0.14, 0.40, mature)
		+ inner * 0.16
		+ vortex * mix(0.0, 0.36, mature) * (0.45 + growth * 0.55);
	a *= pulse * mask * intensity;
	COLOR = vec4(col * a, a);
}
""";

	private const string GrowthRingShaderCode = """
shader_type canvas_item;
render_mode unshaded;

uniform float progress : hint_range(0.0, 1.0) = 0.0;
uniform vec4 tint : source_color = vec4(0.62, 0.78, 1.0, 0.95);
uniform vec4 dim_tint : source_color = vec4(0.55, 0.62, 0.78, 0.34);
uniform float ticks = 24.0;
uniform float flash_slot = -1.0;
uniform float flash_pulse : hint_range(0.0, 1.0) = 0.0;
uniform vec4 flash_tint : source_color = vec4(1.0, 0.93, 0.72, 1.0);

void fragment() {
	vec2 p = UV * 2.0 - 1.0;
	float r = length(p);
	float band = smoothstep(0.72, 0.78, r) * (1.0 - smoothstep(0.92, 0.98, r));
	float ang = atan(p.x, -p.y);
	float u = ang < 0.0 ? ang + TAU : ang;
	float slot = u / TAU * ticks;
	float idx = floor(slot);
	float frac = fract(slot);
	float gap = smoothstep(0.10, 0.20, frac) * (1.0 - smoothstep(0.80, 0.90, frac));
	float lit_exact = clamp(progress, 0.0, 1.0) * ticks;
	float filled = clamp(lit_exact - idx, 0.0, 1.0);
	float pulse = 0.84 + 0.16 * sin(TIME * 2.6 - idx * 0.55);
	float flash = (abs(idx - flash_slot) < 0.5) ? clamp(flash_pulse, 0.0, 1.0) : 0.0;
	vec3 col = mix(dim_tint.rgb, tint.rgb, filled);
	col = mix(col, flash_tint.rgb, flash * 0.85);
	col *= 0.70 + 0.30 * filled;
	float alpha = mix(dim_tint.a, tint.a, filled) * band * gap;
	alpha *= mix(1.0, pulse, filled);
	alpha = clamp(alpha + flash * 0.55, 0.0, 1.0);
	COLOR = vec4(col * (1.0 + flash * 0.9), alpha);
}
""";

	public override void _Process(double delta) {
		if (!_initialized) return;
		if (SkipRender) { if (ProfEnabled) AccumProf(delta, 0, 0, 0); return; }
		bool prof = ProfEnabled;
		if (prof) _swRender.Restart();
		RenderShapes();
		UpdateFieldObjects((float)delta);
		RenderFieldObjects();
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
			double tickMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
			GD.Print($"[ECSPROF] fps={_statFrames / _statTimer:F1} render={_statRender / _statFrames:F2}ms/f shape(mm)={_statTotalShape / _statFrames:F2}ms/f text={_statTotalText / _statFrames:F2}ms/f phys={_statPhys / _statFrames:F2}ms/f balls={_ballCount} fields={_physics.FieldCount}");
			if (ProfEnabled) {
				GD.Print($"[ECSPROF2] textDraw={_profTextTicks * tickMs / _statFrames:F3}ms/f badge={_profBadgeTicks * tickMs / _statFrames:F3}ms/f tips={_profTipTicks * tickMs / _statFrames:F3}ms/f rebuild={_profRebuildTicks * tickMs / _statFrames:F3}ms/f rebuilds={_profRebuilds} badges={_profBadges} tips={_profTips}");
			}
			_statFrames = 0; _statTimer = 0; _statRender = 0; _statPhys = 0; _statText = 0; _statBadge = 0; _statTotalShape = 0; _statTotalText = 0;
			_profTextTicks = 0; _profBadgeTicks = 0; _profTipTicks = 0; _profRebuildTicks = 0;
			_profRebuilds = 0; _profTips = 0; _profBadges = 0;
		}
	}

	/// <summary>写入 MultiMesh 并提交几何层，返回耗时（ms）。</summary>
	private double _statLastTextMs;
	private double _statLastShapeMs;
	private long _profTextTicks, _profBadgeTicks, _profTipTicks, _profRebuildTicks;
	private int _profRebuilds, _profTips, _profBadges;
	private void RenderShapes() {
		bool prof = ProfEnabled;
		double t0 = prof ? _swRender.Elapsed.TotalMilliseconds : 0;
		if (_main is null || !GodotObject.IsInstanceValid(_main)) { _statLastShapeMs = 0; _statLastTextMs = 0; return; }
		bool rootValid = _gameplayRoot is not null && GodotObject.IsInstanceValid(_gameplayRoot);
		bool rootVisible = rootValid && _gameplayRoot.Visible;
		float rootAlpha = rootValid ? _gameplayRoot.Modulate.A : 1f;

		RenderGroup g0 = _group0, g1 = _group1;
		ClearShapes(g0);
		ClearShapes(g1);
		_visible.Clear();

		foreach (ref var chunk in _ecs.Query(in _ballQuery)) {
			Span<BallComp> comps = chunk.GetUsedSpan<BallComp>();
			for (int i = 0; i < comps.Length; i++) {
				Ball b = comps[i].Ball;
				if (b is null || !b.IsAlive || !b.Visible) continue;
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
				_visible.Add(new VisibleBall {
					Ball = b,
					Group = showcase ? (byte)1 : (byte)0,
					Modulate = modulate,
					BodyMod = baseColor
				});
			}
		}
		// 按球 Id 稳定排序：MultiMesh 实例、文本、徽章与提示条的绘制顺序不受 ECS chunk 遍历顺序影响。
		_visible.Sort(static (a, b) => a.Ball.Id.CompareTo(b.Ball.Id));
		if (!SkipMulti) {
			FinishGroup(g0);
			FinishGroup(g1);
		}
		_statLastShapeMs = prof ? _swRender.Elapsed.TotalMilliseconds - t0 : 0;

		// 文字层（文本+徽章+提示），直接复用第一遍收集的可见列表。
		RenderingServer.CanvasItemClear(g0.BadgeRid);
		RenderingServer.CanvasItemClear(g1.BadgeRid);
		double tText0 = prof ? _swRender.Elapsed.TotalMilliseconds : 0;
		for (int i = 0; i < _visible.Count; i++) {
			VisibleBall v = _visible[i];
			Ball b = v.Ball;
			RenderGroup g = v.Group == 0 ? g0 : g1;
			if (prof) {
				long p0 = System.Diagnostics.Stopwatch.GetTimestamp();
				if (!SkipText) DrawTexts(g, b, v.Modulate, v.BodyMod);
				long p1 = System.Diagnostics.Stopwatch.GetTimestamp();
				if (!SkipBadge && b.BadgeVisible) DrawBadge(g.BadgeRid, b, v.Modulate);
				long p2 = System.Diagnostics.Stopwatch.GetTimestamp();
				if (b.HasTips) DrawTips(g.TipRid, b, v.Modulate);
				long p3 = System.Diagnostics.Stopwatch.GetTimestamp();
				_profTextTicks += p1 - p0;
				_profBadgeTicks += p2 - p1;
				_profTipTicks += p3 - p2;
			} else {
				if (!SkipText) DrawTexts(g, b, v.Modulate, v.BodyMod);
				if (!SkipBadge && b.BadgeVisible) DrawBadge(g.BadgeRid, b, v.Modulate);
				if (b.HasTips) DrawTips(g.TipRid, b, v.Modulate);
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

	private Rid EnsureTextRid(ref Rid rid, Rid parentTextRid, int drawOrder) {
		if (!rid.IsValid) {
			rid = RenderingServer.CanvasItemCreate();
			RenderingServer.CanvasItemSetParent(rid, parentTextRid);
			RenderingServer.CanvasItemSetInterpolated(rid, false);
			RenderingServer.CanvasItemSetDrawIndex(rid, drawOrder);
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
		if (cache.DrawOrder == 0) cache.DrawOrder = ++_nextTextOrder;
		bool taboo = b.禁忌;
		int realm = (int)b.境界;
		int rfs = taboo ? 20 : 16 + realm * 2;
		string name = b.名字;
		string realmText = b.RealmName;
		if (string.IsNullOrEmpty(realmText) && taboo) realmText = 设定.禁忌境界名;
		string ageText = b.AgeText;
		bool hasName = !string.IsNullOrEmpty(name);
		bool hasInfo = !string.IsNullOrEmpty(realmText) || !string.IsNullOrEmpty(ageText);

		bool dirty = cache.NameText != name || cache.RealmText != realmText || cache.RealmFontSize != rfs
			|| cache.Taboo != taboo || cache.BodyColor != b.BodyColor || cache.AgeText != ageText;
		if (dirty) {
			cache.NameText = name;
			cache.RealmText = realmText;
			cache.RealmFontSize = rfs;
			cache.Taboo = taboo;
			cache.BodyColor = b.BodyColor;
			cache.AgeText = ageText;
		}
		Vector2 pos = b.Position;
		bool modChanged = cache.LastModulate != modulate;
		if (modChanged) cache.LastModulate = modulate;

		// 名字层（z=15，父 g.NameRid）：只随 modulate（ball.Modulate）；每球唯一 drawIndex。
		if (!hasName) {
			if (cache.HasNameVisible) {
				cache.HasNameVisible = false;
				cache.HasNameModulate = false;
				RenderingServer.CanvasItemSetVisible(cache.NameRid, false);
			}
		} else {
			Rid rid = EnsureTextRid(ref cache.NameRid, g.NameRid, cache.DrawOrder);
			if (cache.NameParentRid != g.NameRid) {
				if (cache.NameParentRid.IsValid) RenderingServer.CanvasItemSetParent(rid, g.NameRid);
				RenderingServer.CanvasItemSetDrawIndex(rid, cache.DrawOrder);
				cache.NameParentRid = g.NameRid;
				cache.HasNameModulate = false;
			}
			if (dirty || !cache.HasNameVisible) {
				long rb0 = ProfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
				RebuildBallName(rid, _font, name);
				if (ProfEnabled) { _profRebuildTicks += System.Diagnostics.Stopwatch.GetTimestamp() - rb0; _profRebuilds++; }
			}
			if (!cache.HasNameVisible) {
				cache.HasNameVisible = true;
				RenderingServer.CanvasItemSetVisible(rid, true);
			}
			RenderingServer.CanvasItemSetTransform(rid, Translation(pos));
			if (modChanged || !cache.HasNameModulate) {
				cache.HasNameModulate = true;
				RenderingServer.CanvasItemSetModulate(rid, modulate);
			}
		}

		// 境界+年龄层（z=4，父 g.InfoRid）：颜色预乘 BodyColor。
		if (!hasInfo) {
			if (cache.HasInfoVisible) {
				cache.HasInfoVisible = false;
				cache.HasInfoModulate = false;
				RenderingServer.CanvasItemSetVisible(cache.InfoRid, false);
			}
		} else {
			Rid rid = EnsureTextRid(ref cache.InfoRid, g.InfoRid, cache.DrawOrder);
			if (cache.InfoParentRid != g.InfoRid) {
				if (cache.InfoParentRid.IsValid) RenderingServer.CanvasItemSetParent(rid, g.InfoRid);
				RenderingServer.CanvasItemSetDrawIndex(rid, cache.DrawOrder);
				cache.InfoParentRid = g.InfoRid;
				cache.HasInfoModulate = false;
			}
			if (dirty || !cache.HasInfoVisible) {
				long rb0 = ProfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
				RebuildBallInfo(rid, _font, b.BodyColor, realmText, rfs, ageText, taboo, realm);
				if (ProfEnabled) { _profRebuildTicks += System.Diagnostics.Stopwatch.GetTimestamp() - rb0; _profRebuilds++; }
			}
			if (!cache.HasInfoVisible) {
				cache.HasInfoVisible = true;
				RenderingServer.CanvasItemSetVisible(rid, true);
			}
			RenderingServer.CanvasItemSetTransform(rid, Translation(pos));
			if (modChanged || !cache.HasInfoModulate) {
				cache.HasInfoModulate = true;
				RenderingServer.CanvasItemSetModulate(rid, modulate);
			}
		}
	}

	/// <summary>名字（z=15 层，仅随 RID modulate）。</summary>
	private static void RebuildBallName(Rid rid, Font font, string name) {
		RenderingServer.CanvasItemClear(rid);
		const int nfs = 25;
		const float nw = 200f;
		float asc = font.GetAscent(nfs);
		float desc = font.GetDescent(nfs);
		float baseY = (asc - desc) * 0.5f;
		float x = -nw * 0.5f;
		font.DrawStringOutline(rid, new Vector2(x, baseY), name, HorizontalAlignment.Center, nw, nfs, 8, Colors.Black, _jst, _dir, _orient);
		font.DrawString(rid, new Vector2(x, baseY), name, HorizontalAlignment.Center, nw, nfs, Colors.White, _jst, _dir, _orient);
	}

	/// <summary>境界+年龄（z=4 层，颜色预乘 BodyColor）。</summary>
	private static void RebuildBallInfo(Rid rid, Font font, Color bc, string realmText, int rfs, string ageText, bool taboo, int realm) {
		RenderingServer.CanvasItemClear(rid);
		if (!string.IsNullOrEmpty(realmText)) {
			Color outlineBase = (taboo ? new Color(0.10f, 0.11f, 0.14f) : new Color(realm / 10f, realm / 10f, realm / 10f)) * bc;
			Color fillBase = (taboo ? new Color(0.90f, 0.92f, 0.96f) : Colors.White) * bc;
			const float w = 160f;
			float asc = font.GetAscent(rfs);
			float desc = font.GetDescent(rfs);
			float baseY = -38f + (asc - desc) * 0.5f;
			float x = -w * 0.5f;
			font.DrawStringOutline(rid, new Vector2(x, baseY), realmText, HorizontalAlignment.Center, w, rfs, 8, outlineBase, _jst, _dir, _orient);
			font.DrawString(rid, new Vector2(x, baseY), realmText, HorizontalAlignment.Center, w, rfs, fillBase, _jst, _dir, _orient);
		}
		if (!string.IsNullOrEmpty(ageText)) {
			const int afs = 16;
			const float w = 160f;
			Color outline = new Color(0.243137f, 0.243137f, 0.243137f) * bc;
			Color fill = Colors.White * bc;
			float asc = font.GetAscent(afs);
			float desc = font.GetDescent(afs);
			float baseY = 40f + (asc - desc) * 0.5f;
			float x = -w * 0.5f;
			font.DrawStringOutline(rid, new Vector2(x, baseY), ageText, HorizontalAlignment.Center, w, afs, 5, outline, _jst, _dir, _orient);
			font.DrawString(rid, new Vector2(x, baseY), ageText, HorizontalAlignment.Center, w, afs, fill, _jst, _dir, _orient);
		}
	}

	private void DrawTips(Rid rid, Ball b, Color modulate) {
		if (ProfEnabled) _profTips++;
		Vector2 pos = b.Position;
		const TextServer.JustificationFlag jst = TextServer.JustificationFlag.None;
		const TextServer.Direction dir = TextServer.Direction.Auto;
		const TextServer.Orientation orient = TextServer.Orientation.Horizontal;
		const int fs = 16;
		Ball.DrawTipList(this, rid, b, b.TipsUp, pos, b.BodyColor, modulate, fs, jst, dir, orient);
		Ball.DrawTipList(this, rid, b, b.TipsDown, pos, b.BodyColor, modulate, fs, jst, dir, orient);
	}

	private static float _tipAsc = -1f;
	private static float _tipDesc;
	private const int TipOutlineWidth = 10;

	/// <summary>每条提示条一个缓存 RID（画字形一次）；每帧只更新其位置与 modulate（预乘 alpha）。</summary>
	internal void DrawTipEntry(Ball.TipEntry entry, Rid parentRid, Vector2 pos, string text, float width, float alpha, Color bodyColor, Color modulate, int fs,
		TextServer.JustificationFlag jst, TextServer.Direction dir, TextServer.Orientation orient) {
		Rid rid = entry.TextRid;
		bool isNew = !rid.IsValid || entry.ParentRid != parentRid;
		if (isNew) {
			if (rid.IsValid) RenderingServer.FreeRid(rid);
			rid = RenderingServer.CanvasItemCreate();
			RenderingServer.CanvasItemSetParent(rid, parentRid);
			RenderingServer.CanvasItemSetInterpolated(rid, false);
			RenderingServer.CanvasItemSetDrawIndex(rid, entry.DrawOrder);
			RenderingServer.CanvasItemSetVisible(rid, true);
			entry.TextRid = rid;
			entry.ParentRid = parentRid;
			entry.CachedText = "";
		}
		if (entry.CachedText != text) {
			entry.CachedText = text;
			RenderingServer.CanvasItemClear(rid);
			if (_tipAsc < 0f) {
				_tipAsc = _font.GetAscent(fs);
				_tipDesc = _font.GetDescent(fs);
			}
			// 原实现用 26px 高的 Label 垂直居中文本；这里把基线同样落在框中心，避免整体上移 13px（上方 tip 偏远、下方 tip 偏近）。
			float baseY = Ball.TipBoxHeight * 0.5f + (_tipAsc - _tipDesc) * 0.5f;
			Color fill = bodyColor;
			Color outline = Colors.Black;
			_font.DrawStringOutline(rid, new Vector2(0f, baseY), text, HorizontalAlignment.Center, width, fs, TipOutlineWidth, outline, jst, dir, orient);
			_font.DrawString(rid, new Vector2(0f, baseY), text, HorizontalAlignment.Center, width, fs, fill, jst, dir, orient);
		}
		Color mod = modulate;
		mod.A *= alpha;
		if (entry.CachedModulate != mod) {
			entry.CachedModulate = mod;
			RenderingServer.CanvasItemSetModulate(rid, mod);
		}
		RenderingServer.CanvasItemSetTransform(rid, Translation(new Vector2(pos.X - width * 0.5f, pos.Y + entry.CurrentY)));
	}

	private void DrawBadge(Rid rid, Ball b, Color modulate) {
		if (ProfEnabled) _profBadges++;
		Span<BallBadge.IconKind> icons = stackalloc BallBadge.IconKind[4];
		int count = BallBadge.CollectIcons(b.开道者, b.LeaderMask, icons);
		if (count == 0) return;
		float contentWidth = BallBadge.ContentWidth(icons[..count]);
		float plateWidth = contentWidth + BallBadge.PlatePadX * 2f;
		float halfWidth = plateWidth * 0.5f;
		Vector2 ballPos = b.Position;
		bool above = BallBadge.IsAbove(ballPos.Y);
		float realmTop = above ? BallBadge.RealmLabelTop : 0f;
		float plateTop = BallBadge.PlateTopFor(above);
		float centerOffset = BallBadge.ComputeCenterOffset(ballPos.X, halfWidth);
		float plateLeft = -halfWidth + centerOffset;

		// 连接线：颜色随公告压暗/淡出同步
		Color connector = BallBadge.Connector * modulate;
		if (above) {
			RenderingServer.CanvasItemAddLine(rid, ballPos + new Vector2(centerOffset, plateTop + BallBadge.PlateHeight + 1f),
				ballPos + new Vector2(0f, realmTop - 1f), connector, 1.3f, true);
		} else {
			RenderingServer.CanvasItemAddLine(rid, ballPos + new Vector2(0f, BallBadge.LabelBottom + 1f),
				ballPos + new Vector2(centerOffset, plateTop - 1f), connector, 1.3f, true);
		}

		// 牌匾（圆角 StyleBoxFlat）：位置为球心 + 局部偏移；颜色预乘 modulate。
		_plateStyle ??= new StyleBoxFlat {
			BorderWidthLeft = 1,
			BorderWidthTop = 1,
			BorderWidthRight = 1,
			BorderWidthBottom = 1,
			CornerRadiusTopLeft = 10,
			CornerRadiusTopRight = 10,
			CornerRadiusBottomLeft = 10,
			CornerRadiusBottomRight = 10
		};
		_plateStyle.BgColor = new Color(0.025f, 0.035f, 0.06f, 0.84f) * modulate;
		_plateStyle.BorderColor = new Color(0.95f, 0.82f, 0.50f, 0.55f) * modulate;
		_plateStyle.Draw(rid, new Rect2(new Vector2(ballPos.X + plateLeft, ballPos.Y + plateTop), new Vector2(plateWidth, BallBadge.PlateHeight)));

		float x = plateLeft + BallBadge.PlatePadX;
		for (int i = 0; i < count; i++) {
			BallBadge.IconKind kind = icons[i];
			float half = BallBadge.HalfWidth(kind);
			Vector2 center = new Vector2(ballPos.X + x + half, ballPos.Y + plateTop + BallBadge.PlateHeight * 0.5f);
			switch (kind) {
				case BallBadge.IconKind.Seal: DrawSeal(rid, center, modulate); break;
				case BallBadge.IconKind.Crown: DrawCrown(rid, center, modulate); break;
				case BallBadge.IconKind.Blades: DrawCrossedBlades(rid, center, modulate); break;
				case BallBadge.IconKind.Gem: DrawJadeGem(rid, center, modulate); break;
			}
			x += half * 2f + BallBadge.IconGap;
		}
	}

	private static StyleBoxFlat _plateStyle;

	private static float _sealTextWidth = -1f;
	private static float _sealTextBaseline;

	private void DrawSeal(Rid rid, Vector2 center, Color modulate) {
		float radius = 12.5f;
		RenderingServer.CanvasItemAddCircle(rid, center, radius, BallBadge.Ink * modulate, true);
		// DrawArc(center, 11.5, 0, Tau, 28, Gold, 2.6, true) 用折线近似
		const float r = 11.5f;
		const int n = 28;
		Span<Vector2> pts = stackalloc Vector2[n + 1];
		Span<Color> cols = stackalloc Color[n + 1];
		Color ringColor = BallBadge.Gold * modulate;
		for (int i = 0; i <= n; i++) {
			float a = i * Mathf.Tau / n;
			pts[i] = new Vector2(center.X + Mathf.Cos(a) * r, center.Y + Mathf.Sin(a) * r);
			cols[i] = ringColor;
		}
		RenderingServer.CanvasItemAddPolyline(rid, pts, cols, 2.6f, true);
		Font font = _fallbackFont;
		if (_sealTextWidth < 0f) {
			_sealTextWidth = font.GetStringSize("道", HorizontalAlignment.Left, -1, 17).X;
			_sealTextBaseline = font.GetAscent(17) - font.GetDescent(17);
		}
		font.DrawString(rid, new Vector2(center.X - _sealTextWidth * 0.5f, center.Y + _sealTextBaseline * 0.5f), "道", HorizontalAlignment.Left,
			-1, 17, BallBadge.GoldSoft * modulate, TextServer.JustificationFlag.None, TextServer.Direction.Auto, TextServer.Orientation.Horizontal);
	}

	private static void FillPolygon(Rid rid, ReadOnlySpan<Vector2> points, Color color) {
		Span<Color> cols = stackalloc Color[points.Length];
		cols.Fill(color);
		RenderingServer.CanvasItemAddPolygon(rid, points, cols, ReadOnlySpan<Vector2>.Empty, default);
	}

	private static void DrawCrown(Rid rid, Vector2 center, Color modulate) {
		Span<Vector2> points = stackalloc Vector2[7];
		points[0] = new(center.X - 10.5f, center.Y + 8f);
		points[1] = new(center.X - 12.5f, center.Y - 6.5f);
		points[2] = new(center.X - 4.5f, center.Y - 1.6f);
		points[3] = new(center.X, center.Y - 11.5f);
		points[4] = new(center.X + 4.5f, center.Y - 1.6f);
		points[5] = new(center.X + 12.5f, center.Y - 6.5f);
		points[6] = new(center.X + 10.5f, center.Y + 8f);
		Span<Vector2> outline = stackalloc Vector2[7];
		for (int i = 0; i < 7; i++) outline[i] = center + (points[i] - center) * 1.16f;
		FillPolygon(rid, outline, BallBadge.Ink * modulate);
		FillPolygon(rid, points, BallBadge.CrownGold * modulate);
		RenderingServer.CanvasItemAddLine(rid, new Vector2(center.X - 8f, center.Y + 5.8f), new Vector2(center.X + 8f, center.Y + 5.8f),
			new Color(0.35f, 0.24f, 0.08f, 0.9f) * modulate, 1.9f, true);
	}

	private static void DrawCrossedBlades(Rid rid, Vector2 center, Color modulate) {
		Vector2 a0 = new(center.X - 8.5f, center.Y + 10f);
		Vector2 a1 = new(center.X + 8.5f, center.Y - 10.5f);
		Vector2 b0 = new(center.X + 8.5f, center.Y + 10f);
		Vector2 b1 = new(center.X - 8.5f, center.Y - 10.5f);
		Color ink = BallBadge.Ink * modulate;
		Color red = BallBadge.BladeRed * modulate;
		Color gold = BallBadge.Gold * modulate;
		RenderingServer.CanvasItemAddLine(rid, a0, a1, ink, 5.8f, true);
		RenderingServer.CanvasItemAddLine(rid, b0, b1, ink, 5.8f, true);
		RenderingServer.CanvasItemAddLine(rid, a0, a1, red, 3.2f, true);
		RenderingServer.CanvasItemAddLine(rid, b0, b1, red, 3.2f, true);
		RenderingServer.CanvasItemAddLine(rid, new Vector2(center.X - 8.5f, center.Y + 6f), new Vector2(center.X - 2.5f, center.Y + 9.5f), gold, 2.6f, true);
		RenderingServer.CanvasItemAddLine(rid, new Vector2(center.X + 8.5f, center.Y + 6f), new Vector2(center.X + 2.5f, center.Y + 9.5f), gold, 2.6f, true);
	}

	private static void DrawJadeGem(Rid rid, Vector2 center, Color modulate) {
		Span<Vector2> gem = stackalloc Vector2[4];
		gem[0] = new(center.X, center.Y - 11f);
		gem[1] = new(center.X + 8.5f, center.Y);
		gem[2] = new(center.X, center.Y + 11f);
		gem[3] = new(center.X - 8.5f, center.Y);
		Span<Vector2> outline = stackalloc Vector2[4];
		for (int i = 0; i < 4; i++) outline[i] = center + (gem[i] - center) * 1.22f;
		FillPolygon(rid, outline, BallBadge.Ink * modulate);
		FillPolygon(rid, gem, BallBadge.Jade * modulate);
		Span<Vector2> inner = stackalloc Vector2[4];
		inner[0] = new(center.X, center.Y - 5.2f);
		inner[1] = new(center.X + 3.8f, center.Y);
		inner[2] = new(center.X, center.Y + 5.2f);
		inner[3] = new(center.X - 3.8f, center.Y);
		FillPolygon(rid, inner, BallBadge.JadeLight * modulate);
		RenderingServer.CanvasItemAddLine(rid, new Vector2(center.X, center.Y - 8f), new Vector2(center.X - 2.6f, center.Y - 2.6f),
			new Color(1f, 1f, 1f, 0.7f) * modulate, 1.4f, true);
	}

	public override void _ExitTree() {
		if (!_initialized) return;
		_initialized = false;
		ClearFieldObjects();
		if (_fieldParticleMeshRid.IsValid) RenderingServer.FreeRid(_fieldParticleMeshRid);
		_fieldParticleMeshRid = default;
		_fieldCircleShader = null!; _fieldRuinAuraShader = null!; _fieldGrowthRingShader = null!;
		_fieldRingQuad = null!; _fieldCoreQuad = null!; _fieldAuraQuad = null!; _fieldSquareQuad = null!; _fieldTimerQuad = null!; _fieldGrowthRingQuad = null!;
		_fieldLightTex = null!;
		_fieldRuinParticleMat = null!; _fieldParticleCurve = null!; _fieldParticleCurveTex = null!;
		for (int i = 0; i < _worldWalls.Count; i++) if (_worldWalls[i].IsValid) _worldWalls[i].Destroy();
		for (int i = 0; i < _duelWalls.Count; i++) if (_duelWalls[i].IsValid) _duelWalls[i].Destroy();
		foreach (var kv in _bodyToBall) {
			if (kv.Key.IsValid) kv.Key.Destroy();
		}
		if (_oppPointBody.IsValid) _oppPointBody.Destroy();
		foreach (var kv in _ballEntity) kv.Key.ReleaseAllTipRids();
		_ecs.Dispose();
		_bodyToBall.Clear();
		_ballEntity.Clear();
		_ballCount = 0;
		_contacts.Clear();
		_contactScratch.Clear();
		_deadScratch.Clear();
		_ballScratch.Clear();
		_rosterCache.Clear();
		_rosterSortScratch.Clear();
		_rosterVersion++;
		_rosterCacheVersion = 0;
		_fieldRemoveScratch.Clear();
		_fieldEntity.Clear();
		_deferred.Clear();
		_deferredScratch.Clear();
		foreach (var kv in _renderCache) {
			if (kv.Value.NameRid.IsValid) RenderingServer.FreeRid(kv.Value.NameRid);
			if (kv.Value.InfoRid.IsValid) RenderingServer.FreeRid(kv.Value.InfoRid);
		}
		_nextTextOrder = 0;
		_renderCache.Clear();
		_visible.Clear();
		if (_group0 is not null) FreeGroup(_group0);
		if (_group1 is not null) FreeGroup(_group1);
	}

	private static void FreeGroup(RenderGroup g) {
		foreach (Rid rid in new[] { g.GlowRid, g.CultRid, g.InfoRid, g.BodyRid, g.TipRid, g.NameRid, g.BadgeRid }) {
			if (rid.IsValid) RenderingServer.FreeRid(rid);
		}
	}
}
