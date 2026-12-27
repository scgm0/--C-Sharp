using System;
using System.Reflection;
using Godot;


/*
 using YantraJS;
using YantraJS.Core;
using Newtonsoft.Json.Converters;
using Arguments = YantraJS.Core.Arguments;
*/
namespace 球武道.scripts;

public partial class Test : Node2D {
	public override void _Ready() {
		// var file = new File();		
		// var label = GetNode<Label>("%Label");
		// var view = GetNode<SubViewport>("SubViewportContainer/SubViewport");
		// for (int i = 0x4E00; i < 0x9FA5; i++) {
		// 	var unicode = (char)i;
		// 	var name = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in unicode), 1).ToString();
		// 	label.Text = name;
		// 	await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
		// 	var image = view.GetTexture().GetImage();
		// 	image.Crop(38, 38);
		// 	image.SavePng($"res://assets/名字/{name}.png");
		// 	GD.Print(name);
		// }
	}

	// Called every frame. 'delta' is the elapsed time since the previous frame.
	public override void _Process(double delta) {
	}
}