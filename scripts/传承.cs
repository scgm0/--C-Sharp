using System;
using Godot;

namespace 球武道.scripts;

/// <summary>
/// 传承：武者寿尽时在陨落处以自身修为凝出的遗产（归属其阵营色，带 0..100 倒计时环）。
/// 同阵营武者可安全领取其遗泽；倒计时归零后传承在原地化作无主「禁地」。
/// 去节点化：不再拥有场景节点，由 BallWorldHost 列表管理并经 RenderingServer 直接绘制。
/// </summary>
public sealed class 传承 {
	internal const string MatureParam = "mature";
	internal const string GrowthParam = "growth";
	internal const string WarmTintParam = "warm_tint";
	internal const string ColdTintParam = "cold_tint";

	public ulong Id;
	public Vector2 Position;
	public double Duration;
	public 设定.属性值 属性;
	public string 名字;
	public string 身份;

	internal FieldVisual Visual;
	internal bool Removed;

	/// <summary>当前倒计时进度 0..100（继承期为倒计时环的填充比例）。</summary>
	public int 计时进度 => _计时;

	private int _计时 = 100;
	private float _elapsed;
	private bool _depleting;
	private bool _announcementDimmed;
	private bool _convertedToRuin;
	private Color _baseModulate = Colors.White;
	private Color _factionModulate = Colors.White;

	public bool Depleting => _depleting;
	public bool ConvertedToRuin => _convertedToRuin;
	public bool AnnouncementDimmed => _announcementDimmed;
	public Color BaseModulate => _baseModulate;
	public Color FactionModulate => _factionModulate;

	/// <summary>初始化（对应原 _Ready）：校验阵营/身份/时长；非法时直接视作禁地。由宿主在创建时调用。</summary>
	internal void Init() {
		if (!设定.阵营.TryGetValue(身份 ?? "", out _factionModulate)) {
			// 没有合法阵营归属的传承直接视作禁地（避免 KeyNotFound 与不可交互状态）。
			ConvertToRuin();
			return;
		}
		// 禁地独立阵营不进入传承态。
		if (身份 == 设定.禁忌阵营) {
			ConvertToRuin();
			return;
		}
		if (Duration <= 0.0) {
			ConvertToRuin();
			return;
		}
		_baseModulate = _factionModulate;
		_announcementDimmed = false;
		_elapsed = 0f;
		_计时 = 100;
	}

	/// <summary>公告聚焦期间压低非目标传承的视觉权重，不改动阵营色本身。</summary>
	public void SetAnnouncementDim(bool dim) {
		if (_announcementDimmed == dim) return;
		_announcementDimmed = dim;
	}

	/// <summary>倒计时推进（等价原 Tween 线性插值 100→0：整数四舍五入）。仅在未暂停的渲染帧由宿主调用。</summary>
	internal void Tick(float dt) {
		if (_depleting || _convertedToRuin || Duration <= 0.0) return;
		_elapsed += dt;
		float t = Mathf.Clamp(_elapsed / (float)Duration, 0f, 1f);
		int newTimer = Mathf.Clamp(Mathf.RoundToInt(100f * (1f - t)), 0, 100);
		if (newTimer != _计时) _计时 = newTimer;
		if (_计时 <= 0) {
			if (_depleting || _convertedToRuin) return;
			ConvertToRuin();
		}
	}

	public AnnouncementSubjectSnapshot CreateAnnouncementSubject(AnnouncementRole role = AnnouncementRole.Subject, string displayName = null) {
		return new AnnouncementSubjectSnapshot {
			InstanceId = Id,
			Generation = 1,
			EntityGeneration = 1,
			Name = displayName ?? 名字 ?? "",
			RealmName = "传承",
			FactionColor = _baseModulate,
			Role = role,
			SnapshotPosition = Position,
			IsBuilding = true
		};
	}

	private static string FormatAmount(double amount) {
		return Mathf.Abs((float)amount) < 10.0 ? amount.ToString("F1") : Mathf.Round(amount).ToString();
	}

	private static double SafeValue(double? value, double fallback = 0.0) {
		if (value is null) return fallback;
		double v = value.Value;
		if (double.IsNaN(v) || double.IsInfinity(v)) return fallback;
		return v;
	}

	public void OnBallEntered(Ball ball) {
		if (ball is null || _depleting || !ball.IsAlive) return;
		// 只有同阵营武者可安全领取传承；「无」/禁忌之球不会领取四色传承。
		if (ball.身份 != 身份) return;
		ClaimByHeir(ball);
	}

	private void ClaimByHeir(Ball ball) {
		_depleting = true;
		double aptitude = SafeValue(属性.资质);
		double cultivation = SafeValue(属性.修为);
		double lifeBonus = Mathf.CeilToInt(ball.生命上限 * 0.1 + SafeValue(属性.生命));
		// 同阵营领取：遗泽完整继承，并额外获得 10% 生命上限的恢复。
		if (aptitude != 0.0) ball.应用属性(设定.属性名.资质, aptitude);
		if (cultivation != 0.0) ball.应用属性(设定.属性名.修为, cultivation);
		if (lifeBonus != 0.0) ball.应用属性(设定.属性名.生命, lifeBonus);
		VisualFx.Pickup(Position, _factionModulate);
		// 合并为一条日志并展示领取后继承者的完整属性，避免只显示名字看不到获得内容。
		string gains = $"资质 +{FormatAmount(aptitude)} 修为 +{FormatAmount(cultivation)} 生命 +{lifeBonus}";
		GlData.MainLog(
			$"[color={ball.BodyColor.ToHtml()}][b]{ball.名字}【{ball.RealmName}】[/b][/color]继承了[color={_factionModulate.ToHtml()}][b]【{名字}】[/b][/color]的传承：{gains}\n[font_size=18]{ball.FormatAttributes()}[/font_size]",
			false);
		DisableAndFree();
	}

	/// <summary>倒计时归零：传承原地释放，并在同一位置生成「禁地」。延迟到物理步之后创建禁地，保持原 CallDeferred 语义。</summary>
	private void ConvertToRuin() {
		if (_convertedToRuin || _depleting) return;
		_convertedToRuin = true;
		AnnouncementRegistry.MarkGone(Id, 1, Position);
		Vector2 pos = Position;
		var inherit = 属性;
		string ruinName = 名字;
		Removed = true;
		BallWorld.QueueDeferred(() => {
			if (!BallWorld.IsFieldWorldValid()) return;
			BallWorld.SpawnRuin(pos, ruinName, inherit);
			GlData.MainLog(
				$"[color={_factionModulate.ToHtml()}][b]【{ruinName}】[/b][/color]的传承倒计时归零，化作无主禁地",
				false);
		});
	}

	private void DisableAndFree() {
		_depleting = true;
		AnnouncementRegistry.MarkGone(Id, 1, Position);
		Removed = true;
	}
}
