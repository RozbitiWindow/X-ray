namespace XRay.App.ViewModels;

public sealed class AboutViewModel : PageViewModel
{
    public override string Title => "About X-RAY";
    public override string Glyph => "";
    public string Version => "Version " + (typeof(AboutViewModel).Assembly.GetName().Version?.ToString(3) ?? "2.1.5");
}
