using System.Collections.Generic;
using Godot;

namespace 球武道.scripts;

/// <summary>池化的轻量 2D 反馈特效：扩散环与爆裂星芒，全部由共享加法着色器驱动。</summary>
internal static class VisualFx {
	private const float QuadSize = 128f;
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

	private static Node2D _root;
	private static QuadMesh _quad;
	private static ShaderMaterial _ringMaterial;
	private static ShaderMaterial _burstMaterial;
	private static readonly Stack<Effect> Pool = new();
	private static readonly List<Effect> Active = new(16);

	public static void Init(Node parent) {
		Shutdown();
		_root = new Node2D {
			Name = "VisualFx",
			ZIndex = 8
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
	}

	public static void Shutdown() {
		if (_root is not null && GodotObject.IsInstanceValid(_root)) {
			_root.QueueFree();
		}
		Active.Clear();
		Pool.Clear();
		_root = null;
		_quad = null;
		_ringMaterial = null;
		_burstMaterial = null;
	}

	public static void Tick(double delta) {
		if (_root is null || Active.Count == 0) return;
		float fdelta = (float)delta;
		for (int i = Active.Count - 1; i >= 0; i--) {
			var effect = Active[i];
			effect.Age += fdelta;
			float local = effect.Age - effect.Delay;
			if (local < 0f) continue;
			if (!effect.Node.Visible) effect.Node.Visible = true;
			float t = Mathf.Clamp(local / effect.Duration, 0f, 1f);
			effect.Node.Scale = Vector2.One * (Mathf.Lerp(effect.StartScale, effect.EndScale, t) / QuadSize);
			effect.Node.SetInstanceShaderParameter(ProgressParam, t);
			if (t >= 1f) {
				Release(i);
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
				Visible = false
			};
			_root.AddChild(node);
			effect = new Effect { Node = node };
		}
		effect.Node.Material = burst ? _burstMaterial : _ringMaterial;
		effect.Node.Modulate = color;
		effect.Node.Visible = true;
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
		effect.Node.Visible = delay <= 0f;
		effect.Node.GlobalPosition = pos;
		effect.Node.Scale = Vector2.One * (startSize / QuadSize);
		effect.Node.SetInstanceShaderParameter(ThicknessParam, thickness);
		effect.Node.SetInstanceShaderParameter(ProgressParam, 0f);
		Active.Add(effect);
	}

	private static void Burst(Vector2 pos, Color color, float startSize, float endSize, float duration, float seed = 0.37f) {
		if (_root is null) return;
		var effect = Acquire(true, color);
		effect.Age = 0f;
		effect.Delay = 0f;
		effect.Duration = Mathf.Max(duration, 0.01f);
		effect.StartScale = startSize;
		effect.EndScale = endSize;
		effect.Seed = seed;
		effect.Node.GlobalPosition = pos;
		effect.Node.Scale = Vector2.One * (startSize / QuadSize);
		effect.Node.SetInstanceShaderParameter(SeedParam, seed);
		effect.Node.SetInstanceShaderParameter(ProgressParam, 0f);
		Active.Add(effect);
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

	public static void Death(Vector2 pos, Color color) {
		Shockwave(pos, color, 26f, 150f, 0.46f, 0.09f);
		Shockwave(pos, color.Lightened(0.25f), 38f, 210f, 0.58f, 0.055f, 0.06f);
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
}
