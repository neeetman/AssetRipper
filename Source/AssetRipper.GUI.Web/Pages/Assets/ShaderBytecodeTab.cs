using AssetRipper.Assets;
using AssetRipper.GUI.Web.Paths;

namespace AssetRipper.GUI.Web.Pages.Assets;

internal sealed class ShaderBytecodeTab : AssetHtmlTab
{
	private readonly string url;

	public ShaderBytecodeTab(IUnityObjectBase asset, AssetPath path) : base(asset)
	{
		url = AssetAPI.GetShaderBytecodeUrl(path);
	}

	public override string DisplayName => "DXBC";
	public override string HtmlName => "shader-bytecode";
	public override bool Enabled => AssetAPI.HasShaderBytecode(Asset);

	public override void Write(TextWriter writer)
	{
		new P(writer).Close("Download compiled DXBC programs and serialized parameter bindings. This is not the original Shader Graph source.");
		using (new Div(writer).WithClass("text-center").End())
		{
			SaveButton.Write(writer, url, $"{Asset.GetBestName()}.dxbc.zip");
		}
	}
}
