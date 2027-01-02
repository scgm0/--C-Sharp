using System.Collections.Generic;
using Godot;

namespace 球武道.scripts;

/// <summary>池化的轻量 2D 反馈特效：扩散环与爆裂星芒，全部由共享加法着色器驱动。</summary>
public enum DeathFxStyle {
	Normal,
	OldAge,
	Combat,
	Ruin
}

internal static class VisualFx {
	private const float QuadSize = 128f;
	private const float AbsorbQuadSize = 48f;
	private static readonly StringName ProgressParam = "progress";
	private static readonly StringName ThicknessParam = "thickness";
	private static readonly StringName SeedParam = "seed";
	private static readonly Color Gold = new(0.96f, 0.82f, 0.48f);

	private sealed class Effect {
		public MeshInstance2D Node;
		public float Age;
		public float Delay;
		public float Duration;
		public float StartScale;
		public float EndScale;
		public float Thickness;
		public float Seed;
	}

	private sealed class AbsorbOrb {
		public MeshInstance2D Node;
		public Vector2 StartPos;
		public Vector2 LastTargetPos;
		public Vector2 CurveOffset;
		public float Age;
		public float Delay;
		public float Duration;
		public float Size;
		public Color Tint;
		public object Target;
		public bool PulseOnArrive;
		public bool Started;
	}

	private static Node2D _root;
	private static QuadMesh _quad;
	private static QuadMesh _absorbQuad;
	private static ShaderMaterial _ringMaterial;
	private static ShaderMaterial _burstMaterial;
	private static ShaderMaterial _absorbMaterial;
	private static readonly Stack<Effect> Pool = new();
	private static readonly List<Effect> Active = new(16);
	private static readonly Stack<MeshInstance2D> AbsorbPool = new();
	private static readonly List<AbsorbOrb> AbsorbActive = new(32);

	public static void Init(Node parent) {
		Shutdown();
		// 轻量短命特效池无需物理插值；关闭插值可避免新池化节点/首帧延迟变换在屏幕原点闪现一帧。
		_root = new Node2D {
			Name = "VisualFx",
			ZIndex = 8,
			PhysicsInterpolationMode = Node.PhysicsInterpolationModeEnum.Off
		};
		parent.AddChild(_root);
		_quad = new QuadMesh {
			Size = new Vector2(QuadSize, QuadSize),
			FlipFaces = true
		};
		_ringMaterial = new ShaderMaterial {
			Shader = GD.Load<Shader>("res://assets/shockwave.gdshader")
		};
		_burstMaterial = new ShaderMaterial {
			Shader = GD.Load<Shader>("res://assets/spark_burst.gdshader")
		};
		_absorbQuad = new QuadMesh {
			Size = new Vector2(AbsorbQuadSize, AbsorbQuadSize),
			FlipFaces = true
		};
		_absorbMaterial = new ShaderMaterial {
			Shader = GD.Load<Shader>("res://assets/absorb.gdshader")
		};
	}

	public static void Shutdown() {
		if (_root is not null && GodotObject.IsInstanceValid(_root)) {
			_root.QueueFree();
		}
		Active.Clear();
		Pool.Clear();
		AbsorbActive.Clear();
		AbsorbPool.Clear();
		_root = null;
		_quad = null;
		_absorbQuad = null;
		_ringMaterial = null;
		_burstMaterial = null;
		_absorbMaterial = null;
	}

	public static void Tick(double delta) {
		if (_root is null) return;
		float fdelta = (float)delta;
		for (int i = Active.Count - 1; i >= 0; i--) {
			var effect = Active[i];
			effect.Age += fdelta;
			float local = effect.Age - effect.Delay;
			if (local < 0f) continue;
			if (!effect.Node.Visible) {
				effect.Node.Visible = true;
				effect.Node.ResetPhysicsInterpolation();
			}
			float t = Mathf.Clamp(local / effect.Duration, 0f, 1f);
			effect.Node.Scale = Vector2.One * (Mathf.Lerp(effect.StartScale, effect.EndScale, t) / QuadSize);
			effect.Node.SetInstanceShaderParameter(ProgressParam, t);
			if (t >= 1f) {
				Release(i);
			}
		}
		for (int i = AbsorbActive.Count - 1; i >= 0; i--) {
			var orb = AbsorbActive[i];
			orb.Age += fdelta;
			float local = orb.Age - orb.Delay;
			if (local < 0f) continue;
			float t = Mathf.Clamp(local / orb.Duration, 0f, 1f);
			Vector2 targetPos = orb.LastTargetPos;
			bool targetAlive = orb.Target switch {
				Ball targetBall => targetBall.IsAlive,
				Node2D targetNode => targetNode is not null && GodotObject.IsInstanceValid(targetNode) && targetNode.IsInsideTree(),
				_ => false
			};
			if (targetAlive) {
				targetPos = orb.Target is Ball b ? b.Position : ((Node2D)orb.Target).GlobalPosition;
				orb.LastTargetPos = targetPos;
			}
			float eased = t * t;
			Vector2 pos = orb.StartPos.Lerp(targetPos, eased) + orb.CurveOffset * Mathf.Sin(t * Mathf.Pi) * (1f - eased * 0.35f);
			float alpha = orb.Tint.A * Mathf.Clamp((1f - t) / 0.22f, 0f, 1f);
			orb.Node.GlobalPosition = pos;
			orb.Node.Scale = Vector2.One * Mathf.Lerp(orb.Size, 0.18f, t);
			orb.Node.Modulate = new Color(orb.Tint.R, orb.Tint.G, orb.Tint.B, alpha);
			if (!orb.Started) {
				orb.Started = true;
				orb.Node.Visible = true;
				orb.Node.ResetPhysicsInterpolation();
			}
			if (t >= 1f) {
				if (orb.PulseOnArrive && targetAlive && orb.Target is Ball kb) {
					kb.PlayGlowPulse();
				}
				ReleaseAbsorb(i);
			}
		}
	}

	private static Effect Acquire(bool burst, Color color) {
		Effect effect = null;
		while (Pool.Count > 0) {
			var candidate = Pool.Pop();
			if (GodotObject.IsInstanceValid(candidate.Node)) {
				effect = candidate;
				break;
			}
		}
		if (effect is null) {
			var node = new MeshInstance2D {
				Mesh = _quad,
				Visible = false
			};
			_root.AddChild(node);
			effect = new Effect { Node = node };
		}
		effect.Node.Material = burst ? _burstMaterial : _ringMaterial;
		effect.Node.Modulate = color;
		return effect;
	}

	private static void Shockwave(Vector2 pos, Color color, float startSize, float endSize, float duration, float thickness = 0.10f, float delay = 0f) {
		if (_root is null) return;
		var effect = Acquire(false, color);
		effect.Age = 0f;
		effect.Delay = delay;
		effect.Duration = Mathf.Max(duration, 0.01f);
		effect.StartScale = startSize;
		effect.EndScale = endSize;
		effect.Thickness = thickness;
		effect.Node.GlobalPosition = pos;
		effect.Node.Scale = Vector2.One * (startSize / QuadSize);
		effect.Node.SetInstanceShaderParameter(ThicknessParam, thickness);
		effect.Node.SetInstanceShaderParameter(ProgressParam, 0f);
		// 等位置和参数就绪后再显示；显示后重置物理插值，避免池化节点首帧仍绘制在旧位置。
		effect.Node.Visible = delay <= 0f;
		if (delay <= 0f) {
			effect.Node.ResetPhysicsInterpolation();
		}
		Active.Add(effect);
	}

	private static void Burst(Vector2 pos, Color color, float startSize, float endSize, float duration, float seed = 0.37f, float delay = 0f) {
		if (_root is null) return;
		var effect = Acquire(true, color);
		effect.Age = 0f;
		effect.Delay = delay;
		effect.Duration = Mathf.Max(duration, 0.01f);
		effect.StartScale = startSize;
		effect.EndScale = endSize;
		effect.Seed = seed;
		effect.Node.GlobalPosition = pos;
		effect.Node.Scale = Vector2.One * (startSize / QuadSize);
		effect.Node.SetInstanceShaderParameter(SeedParam, seed);
		effect.Node.SetInstanceShaderParameter(ProgressParam, 0f);
		// 延迟星芒在延迟期间保持隐藏，到点再由 Tick 显示并重置插值，避免提前闪现。
		effect.Node.Visible = delay <= 0f;
		if (delay <= 0f) {
			effect.Node.ResetPhysicsInterpolation();
		}
		Active.Add(effect);
	}

	private static MeshInstance2D AcquireAbsorbNode() {
		while (AbsorbPool.Count > 0) {
			var candidate = AbsorbPool.Pop();
			if (GodotObject.IsInstanceValid(candidate)) return candidate;
		}
		var node = new MeshInstance2D {
			Mesh = _absorbQuad,
			Material = _absorbMaterial,
			ZIndex = 2,
			Visible = false
		};
		_root.AddChild(node);
		return node;
	}

	private static void ReleaseAbsorb(int index) {
		var orb = AbsorbActive[index];
		int last = AbsorbActive.Count - 1;
		if (index < last) AbsorbActive[index] = AbsorbActive[last];
		AbsorbActive.RemoveAt(last);
		orb.Node.Visible = false;
		AbsorbPool.Push(orb.Node);
	}

	/// <summary>战死：让受害者的能量光点从爆散处沿弧线加速汇入对手（若对手存活则触发其受击脉冲）。</summary>
	private static void AbsorbStream(Vector2 pos, Color color, Color accent, object target) {
		if (_root is null || target is null) return;
		Vector2 targetPos;
		if (target is Ball tb) {
			if (!tb.IsAlive) return;
			targetPos = tb.Position;
		} else if (target is Node2D tn) {
			if (!GodotObject.IsInstanceValid(tn)) return;
			targetPos = tn.GlobalPosition;
		} else {
			return;
		}
		int count = 24;
		Vector2 dir = targetPos - pos;
		if (dir.LengthSquared() < 1f) dir = Vector2.Right;
		dir = dir.Normalized();
		Vector2 perp = new(-dir.Y, dir.X);
		for (int i = 0; i < count; i++) {
			float angle = i * 2.399963f;
			float radius = 8f + (i % 4) * 3.5f;
			Vector2 startOffset = new(Mathf.Cos(angle) * radius, Mathf.Sin(angle) * radius);
			float side = (i % 2 == 0) ? 1f : -1f;
			float curve = side * (18f + (i % 5) * 7f);
			var orb = new AbsorbOrb {
				Node = AcquireAbsorbNode(),
				StartPos = pos + startOffset,
				LastTargetPos = targetPos,
				CurveOffset = perp * curve,
				Age = 0f,
				Delay = (i % 8) * 0.012f,
				Duration = 0.34f + (i % 4) * 0.06f,
				Size = 0.55f + (i % 3) * 0.14f,
				Tint = color.Lerp(accent, 0.35f).Lightened(0.32f),
				Target = target,
				PulseOnArrive = (i % 4 == 0)
			};
			AbsorbActive.Add(orb);
		}
	}

	private static void Release(int index) {
		var effect = Active[index];
		int last = Active.Count - 1;
		if (index < last) Active[index] = Active[last];
		Active.RemoveAt(last);
		effect.Node.Visible = false;
		Pool.Push(effect);
	}

	public static void Spawn(Vector2 pos, Color color) {
		Shockwave(pos, color, 24f, 94f, 0.34f, 0.11f);
	}

	public static void Hit(Vector2 pos, Color color) {
		Shockwave(pos, color, 12f, 64f, 0.22f, 0.16f);
		Burst(pos, color, 16f, 62f, 0.24f, 0.37f);
	}

	public static void Death(Vector2 pos, Color color, DeathFxStyle style = DeathFxStyle.Normal, Color? secondary = null, Ball target = null) {
		switch (style) {
			case DeathFxStyle.OldAge: {
				// 寿终：暖金色柔和光环 + 平面内缓慢向外消散的光尘（俯视图，不使用纵向升腾）。
				var pale = color.Lerp(Gold, 0.65f).Lightened(0.28f);
				Shockwave(pos, pale, 18f, 86f, 1.00f, 0.11f);
				Shockwave(pos, pale.Lightened(0.25f), 30f, 154f, 1.18f, 0.09f, 0.12f);
				Shockwave(pos, pale, 12f, 54f, 0.72f, 0.065f, 0.03f);
				Burst(pos, pale, 10f, 34f, 1.00f, 0.19f);
				break;
			}
			case DeathFxStyle.Combat: {
				// 战死：受害阵营快速爆裂双环 + 凶手阵营冲击环/星芒，并把能量粒子吸向对手。
				var enemy = secondary ?? color.Lightened(0.25f);
				Shockwave(pos, color, 24f, 160f, 0.34f, 0.20f);
				Shockwave(pos, color.Lightened(0.50f), 30f, 230f, 0.42f, 0.11f);
				Shockwave(pos, enemy, 18f, 124f, 0.34f, 0.16f, 0.02f);
				Burst(pos, color.Lerp(enemy, 0.35f).Lightened(0.40f), 20f, 134f, 0.38f, 0.53f);
				Burst(pos, enemy.Lightened(0.20f), 12f, 78f, 0.30f, 0.81f, 0.05f);
				AbsorbStream(pos, color, enemy, target);
				break;
			}
			case DeathFxStyle.Ruin: {
				// 禁地陨落：禁地色厚重扩散/二次脉冲 + 平面内向禁地旋涡塌缩的能量粒子。
				var ruin = (secondary ?? color).Lightened(0.12f);
				Shockwave(pos, ruin, 28f, 166f, 0.68f, 0.18f);
				Shockwave(pos, color, 22f, 236f, 0.76f, 0.11f, 0.08f);
				Burst(pos, ruin.Lightened(0.40f), 24f, 124f, 0.58f, 0.71f);
				Shockwave(pos, ruin.Lightened(0.25f), 16f, 110f, 0.46f, 0.20f, 0.20f);
				break;
			}
			default: {
				Shockwave(pos, color, 26f, 150f, 0.46f, 0.09f);
				Shockwave(pos, color.Lightened(0.25f), 38f, 210f, 0.58f, 0.055f, 0.06f);
				break;
			}
		}
	}

	public static void Breakthrough(Vector2 pos, Color color) {
		var light = color.Lerp(Gold, 0.35f).Lightened(0.15f);
		Shockwave(pos, light, 32f, 160f, 0.50f, 0.09f);
		Shockwave(pos, light, 36f, 200f, 0.62f, 0.05f, 0.08f);
		Burst(pos, light, 24f, 96f, 0.44f, 0.61f);
	}

	public static void Pickup(Vector2 pos, Color color) {
		Shockwave(pos, color, 20f, 84f, 0.30f, 0.12f);
		Burst(pos, color, 16f, 52f, 0.28f, 0.23f);
	}

	/// <summary>
	/// 同阵营切磋/指导的轻量反馈：同色小涟漪 + 少量星芒，明显弱于敌对命中的混色波纹。
	/// coach=true 时用暖金色调提示「指导」。
	/// </summary>
	public static void Friendly(Vector2 pos, Color color, bool coach) {
		var tint = coach ? color.Lerp(Gold, 0.35f).Lightened(0.18f) : color.Lightened(0.15f);
		Shockwave(pos, tint, 10f, 46f, 0.30f, 0.10f);
		Burst(pos, tint, 8f, 30f, 0.26f, coach ? 0.71f : 0.53f);
	}
}
