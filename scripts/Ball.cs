using System;
using System.Collections.Generic;
using System.ComponentModel;
using Godot;

namespace 球武道.scripts;

public partial class Ball : RigidBody2D {

	[Signal]
	public delegate void 死亡事件EventHandler(string 死因);

	[Signal]
	public delegate void 属性事件EventHandler(设定.属性名 name, double num);

	[Signal]
	public delegate void 攻击事件EventHandler(Ball ball, Ball dBall);

	private 设定.境界 _境界;
	private int _年龄;
	private int _生命 = 100;
	private int _生命上限 = 100;
	private int _寿命 = 80;
	private double _修为;
	private int _击杀数;
	private readonly List<Tip> _tip0S = new();
	private bool _tip0 = true;
	private readonly List<Tip> _tip1S = new();
	private bool _tip1 = true;

	[Export] public int 累计修为;
	[Export] public string 名字;
	[Export] public string 身份;
	[Export] public int 修为上限 = 120;
	public bool 已死;
	[Export] public double 资质 = 0.1;
	public double 伤害 = 1.0;

	public int 击杀数 {
		set {
			_击杀数 = value;
			if (击杀数 % 5 == 0) {
				EmitSignal(SignalName.属性事件, (int)设定.属性名.修为上限, Mathf.CeilToInt(修为上限 * 0.1));
			}

			if (击杀数 % 10 != 0) return;
			EmitSignal(SignalName.属性事件, (int)设定.属性名.寿命, -Mathf.CeilToInt(寿命 * 0.1));
			EmitSignal(SignalName.属性事件, (int)设定.属性名.修为, -修为 * 0.1);
			EmitSignal(SignalName.属性事件, (int)设定.属性名.伤害, 0.1 * 击杀数 * (1.0 + (int)境界 * 0.1));
		}
		get => _击杀数;
	}

	public MeshInstance2D Body;


	[Export]
	public 设定.境界 境界 {
		set {
			if (!Enum.IsDefined(typeof(设定.境界), value)) {
				throw new InvalidEnumArgumentException(nameof(value));
			}

			_境界 = value;
			Mass = 1 + (int)境界;
			GravityScale = (float)(1.0 - (int)境界 * 0.2);
			GetNode<Label>("%境界").Text = 境界.ToString();
			GetNode<Label>("%境界").AddThemeFontSizeOverride("font_size", 16 + (int)境界 * 2);
			GetNode<Label>("%境界").AddThemeColorOverride("font_outline_color",
				new((float)((double)境界 / 10.0), (float)((double)境界 / 10.0), (float)((double)境界 / 10.0)));
		}
		get => _境界;
	}

	[Export]
	public double 修为 {
		set {
			_修为 = Mathf.Snapped(value, 0.1);
			((ShaderMaterial)GetNode<MeshInstance2D>("%修为").Material).SetShaderParameter("fill_ratio", 修为 / 修为上限 * 0.5);
			if (修为 > 修为上限) {
				突破();
			}
		}
		get => _修为;
	}

	public double 总修为 { get => 累计修为 + 修为; }

	public int 寿命 {
		set {
			_寿命 = value;
			GetNode<Label>("%年龄").Text = GlData.GetAgeGroup(年龄, 寿命);
			if (年龄 < 寿命) return;
			死("寿尽而亡");
			var cc = GlData.Inherited.Instantiate<传承>();
			cc.名字 = 名字;
			cc.身份 = 身份;
			cc.属性 = new() {
				资质 = 资质 * (1.0 + (int)境界 * 0.1),
				修为 = 总修为 * 0.25 * (1.0 + (int)境界 * 0.1),
				生命 = (生命 * 0.5 + 生命上限 * 0.1) * (1.0 + (int)境界 * 0.1),
				伤害 = 伤害 * (1.0 + (int)境界 * 0.1)
			};
			cc.Duration = 寿命 * (1.0 + (int)境界 * 0.2) * 0.5;
			cc.GlobalPosition = GlobalPosition;
			AddSibling(cc);
		}
		get => _寿命;
	}

	public int 年龄 {
		set {
			_年龄 = value;
			GetNode<Label>("%年龄").Text = GlData.GetAgeGroup(年龄, 寿命);
			if (年龄 < 寿命) return;
			死("寿尽而亡");
			var cc = GlData.Inherited.Instantiate<传承>();
			cc.名字 = 名字;
			cc.身份 = 身份;
			cc.属性 = new() {
				资质 = 资质 * (1.0 + (int)境界 * 0.1),
				修为 = 总修为 * 0.25 * (1.0 + (int)境界 * 0.1),
				生命 = (生命 * 0.5 + 生命上限 * 0.1) * (1.0 + (int)境界 * 0.1),
				伤害 = 伤害
			};
			cc.Duration = 寿命 * (1.0 + (int)境界 * 0.2) * 0.5;
			cc.GlobalPosition = GlobalPosition;
			AddSibling(cc);
		}
		get => _年龄;
	}

	public int 生命上限 {
		set {
			_生命上限 = value;
			((ShaderMaterial)GetNode<MeshInstance2D>("%生命").Material).SetShaderParameter("fill_ratio", (double)生命 / 生命上限 * 0.5);
		}
		get => _生命上限;
	}

	public int 生命 {
		set {
			_生命 = Mathf.Min(value, 生命上限);
			((ShaderMaterial)GetNode<MeshInstance2D>("%生命").Material).SetShaderParameter("fill_ratio", (double)生命 / 生命上限 * 0.5);
		}
		get => _生命;
	}

	public override void _Ready() {
		Body = GetNode<MeshInstance2D>("Body");
		Body.Modulate = 设定.阵营[身份];
		GetNode<Label>("%名字").Text = 名字;
		Name = 名字;
		BodyEntered += OnBodyEntered;
	}

	private void OnBodyEntered(Node body) {
		if (body is Ball 敌人) {
			if (身份 == 敌人.身份) return;
			var 速度 = LinearVelocity.Length() * (1.0 + Mass * 0.2);
			var 敌速 = 敌人.LinearVelocity.Length() * (1.0 + 敌人.Mass * 0.2);
			if (速度 > 敌速) {
				攻击(敌人);
				敌人.攻击(this);
				return;
			}

			if (速度.Equals(敌速) && (int)境界 > (int)敌人.境界) {
				攻击(敌人);
				敌人.攻击(this);
				return;
			}

			if (速度.Equals(敌速) && (int)境界 == (int)敌人.境界) {
				攻击(敌人);
			}
		}
	}

	public void 出生() {
		/* GlData.MainLog(
			$"[color={
				Body.Modulate.ToHtml()
			}][font_size=21]{
				名字
			}[/font_size][/color] 出生了：境界【{
				境界
			}】寿命【{
				年龄
			}/{
				寿命
			}】生命【{
				生命
			}/{
				生命上限
			}】修为【{
				修为
				:F1}/{
				修为上限
			}】资质【{
				资质
				:F1}】伤害【{
				伤害
				:F1}】"); */
		死亡事件 += 死因 => {
			var par = GlData.Particles.Instantiate<GpuParticles2D>();
			par.Emitting = true;
			par.Modulate = Body.Modulate;
			par.GlobalPosition = GlobalPosition;
			par.Lifetime *= Engine.TimeScale;
			AddSibling(par);
			GlData.MainLog($"[color={Body.Modulate.ToHtml()}][font_size=21]{名字}【{境界}】[/font_size][/color]{死因}：享年{年龄}岁");
		};

		属性事件 += (name, num) => {
			if (num == 0) return;
			AddTip($"{name} {(num > 0 ? $"+{num:F1}" : num):F1}", num < 0);
			switch (name) {
				case 设定.属性名.寿命:
					寿命 += (int)num;
					break;
				case 设定.属性名.年龄:
					年龄 += (int)num;
					break;
				case 设定.属性名.生命上限:
					生命上限 += (int)num;
					break;
				case 设定.属性名.生命:
					生命 += (int)num;
					break;
				case 设定.属性名.修为上限:
					修为上限 += (int)num;
					break;
				case 设定.属性名.修为:
					修为 += num;
					break;
				case 设定.属性名.资质:
					资质 += num;
					break;
				case 设定.属性名.伤害:
					伤害 += num;
					break;
				default: throw new ArgumentOutOfRangeException(nameof(name), name, null);
			}
		};

		AddToGroup("武者");
	}

	public override void _PhysicsProcess(double delta) {
		if (_tip0S.Count > 0 && _tip0) {
			_tip0 = false;
			AddChild(_tip0S[0]);
			_tip0S.RemoveAt(0);
			GetTree().CreateTimer(0.4).Timeout += () => _tip0 = true;
		}

		if (_tip1S.Count <= 0 || !_tip1) return;
		_tip1 = false;
		AddChild(_tip1S[0]);
		_tip1S.RemoveAt(0);
		GetTree().CreateTimer(0.4).Timeout += () => _tip1 = true;
	}

	private void 过月() { 修为 += 资质; }

	private void 过年() { 年龄 += 1; }

	private void 攻击(Ball 敌人) {
		var 攻击力 = Mathf.CeilToInt(15 * ((int)境界 * 1.25 + 1.0) * 伤害);
		var 收获 = Mathf.Min(Mathf.Min(
				Mathf.Snapped(敌人.修为上限 * 0.05 * (1.0 - (int)境界 * 0.05) * (1.0 + 资质 / (1.0 + (int)境界 * 0.1)), 0.1),
				攻击力 * (1.0 + 资质 + (int)境界 * 0.1)),
			敌人.修为上限 * (1.0 + (int)境界 * 0.1) * (敌人.资质 / (int)境界));
		敌人.EmitSignal(SignalName.属性事件, (int)设定.属性名.生命, -攻击力);
		EmitSignal(SignalName.属性事件, (int)设定.属性名.修为, 收获);
		if (敌人.生命 > 0) return;

		敌人.死(this);

		击杀数++;

		var x = 敌人.修为上限 * 0.1;

		if (境界 <= 敌人.境界) {
			x += 敌人.累计修为 * 0.05;
			x += GD.RandRange(敌人.修为 * 0.7, 敌人.修为);
			x *= 1 + (敌人.境界 - 境界) * 0.1;
			EmitSignal(SignalName.属性事件,
				(int)设定.属性名.资质,
				Mathf.Snapped(Mathf.Max(敌人.资质 * 0.75 * (1.0 + (int)敌人.境界 * 0.1), 0.1), 0.1));
		} else {
			x += 敌人.累计修为 * 0.05 / (境界 - 敌人.境界 + 1);
			x += (1 / (double)(境界 - 敌人.境界)) * GD.RandRange(敌人.修为 * 0.5, 敌人.修为 * 0.8);
			EmitSignal(SignalName.属性事件,
				(int)设定.属性名.资质,
				Mathf.Snapped(Mathf.Max(敌人.资质 * 0.5 / (境界 - 敌人.境界 + 1), 0.1), 0.1));
		}

		EmitSignal(SignalName.属性事件, (int)设定.属性名.修为, Mathf.Snapped(x, 0.1));
	}

	private void 死(Ball 敌人) {
		if (敌人 == this) return;
		死($"被 [color={
			敌人.Body.Modulate.ToHtml()
		}][font_size=21]{
			敌人.名字
		}【{
			敌人.境界
		}】[/font_size][/color]杀死了");
	}

	public async void 死(string 死因 = "") {
		已死 = true;
		RemoveFromGroup("武者");
		RemoveFromGroup(身份);
		Body.Visible = false;
		EmitSignal(SignalName.死亡事件, 死因);
		SetDeferred("sleeping", true);
		SetDeferred("freeze", true);
		GetNode("CollisionShape2D").SetDeferred("disabled", true);
		await ToSignal(GetTree().CreateTimer(2), Timer.SignalName.Timeout);
		// GlData.Instance.BallReturnPoll(this);
		QueueFree();
	}

	private void 突破() {
		if (已死 || 境界 == 设定.境界.武圣) return;
		累计修为 += 修为上限;
		var old修为上限 = 修为上限;
		RemoveFromGroup(境界.ToString());
		境界++;
		AddToGroup(境界.ToString());
		Mul(this, 设定.属性[境界]);
		EmitSignal(SignalName.属性事件, (int)设定.属性名.生命, (int)(生命上限 * 0.1));
		EmitSignal(SignalName.属性事件, (int)设定.属性名.资质, (int)境界 * 0.05);
		GlData.MainLog(
			$"[color={
				Body.Modulate.ToHtml()
			}][font_size=21]{
				名字
			}[/font_size][/color] 突破了[color={
				Body.Modulate.ToHtml()
			}][font_size=21]【{
				境界
			}】[/font_size][/color]：寿命【{
				年龄
			}/{
				寿命
			}】生命【{
				生命
			}/{
				生命上限
			}】修为【{
				修为 - old修为上限
				:F1}/{
				修为上限
			}】资质【{
				资质
				:F1}】伤害【{
				伤害
				:F1}】");
		修为 -= old修为上限;
		if (!GlData.境界组.TryAdd(境界, true)) return;
		var 属性 = new 设定.属性值 {
			寿命 = (int)(寿命 * 0.2),
			生命 = (int)(生命上限 * 0.1),
			资质 = 0.3 * (1.0 + (int)境界 * 0.1) + (int)境界 * 0.1,
			伤害 = 0.1 + (int)境界 * 0.02
		};
		GlData.MainLog($"[color={
			Body.Modulate.ToHtml()
		}][font_size=21]【{
			名字
		}】[/font_size][/color]率先突破到[color={
			Body.Modulate.ToHtml()
		}][font_size=21]【{
			境界
		}】[/font_size][/color]\n寿命 +{
			属性.寿命
		} 生命 +{
			属性.生命
		} 资质 +{
			属性.资质
			:F1} 伤害 +{
			属性.伤害
			:F1}",
			true);
		EmitSignal(SignalName.属性事件, (int)设定.属性名.寿命, (Variant)属性.寿命);
		EmitSignal(SignalName.属性事件, (int)设定.属性名.生命, (Variant)属性.生命);
		EmitSignal(SignalName.属性事件, (int)设定.属性名.资质, (Variant)属性.资质);
		EmitSignal(SignalName.属性事件, (int)设定.属性名.伤害, (Variant)属性.伤害);

		var x = $"[color={
			Body.Modulate.ToHtml()
		}][font_size=21]【{
			境界.ToString()
		}】[/font_size][/color]开道者[color={
			Body.Modulate.ToHtml()
		}][font_size=21]【{
			名字
		}】[/font_size][/color]";

		死亡事件 += 死因 => { GlData.MainLog($"{x}{死因}", true); };
	}

	private void AddTip(string text, bool 正负) {
		var tip = GlData.Tip.Instantiate<Tip>();
		tip.Text = text;
		tip.正负 = 正负;
		tip.AddThemeColorOverride("font_color", Body.Modulate);
		if (!正负) {
			tip.Position = tip.Position with { Y = -30 };
			_tip0S.Add(tip);
		} else {
			tip.Position = tip.Position with { Y = 5 };
			_tip1S.Add(tip);
		}
	}

	public static void Add(Ball a, 设定.属性值 b) {
		if (b.寿命 != null) a.寿命 += Mathf.CeilToInt((double)b.寿命);
		if (b.年龄 != null) a.年龄 += Mathf.CeilToInt((double)b.年龄);
		if (b.生命上限 != null) a.生命上限 += Mathf.CeilToInt((double)b.生命上限);
		if (b.生命 != null) a.生命 += Mathf.CeilToInt((double)b.生命);
		if (b.修为上限 != null) a.修为上限 += Mathf.CeilToInt((double)b.修为上限);
		if (b.修为 != null) a.修为 += (double)b.修为;
		if (b.资质 != null) a.资质 += (double)b.资质;
	}

	static private void Mul(Ball a, 设定.属性值 b) {
		if (b.寿命 != null) a.寿命 = (int)(a.寿命 * b.寿命);
		if (b.年龄 != null) a.年龄 = (int)(a.年龄 * b.年龄);
		if (b.生命上限 != null) a.生命上限 = (int)(a.生命上限 * b.生命上限);
		if (b.生命 != null) a.生命 = (int)(a.生命 * b.生命);
		if (b.修为上限 != null) a.修为上限 = (int)(a.修为上限 * b.修为上限);
		if (b.修为 != null) a.修为 *= (double)b.修为;
		if (b.资质 != null) a.资质 *= (double)b.资质;
		if (b.伤害 != null) a.伤害 = Mathf.Snapped(a.伤害 * (double)b.伤害, 0.1);
	}
}