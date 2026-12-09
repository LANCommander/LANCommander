namespace LANCommander.Launcher.ViewModels.Overlay;

/// <summary>Screenshot and recording controls, plus the most recent capture.</summary>
public sealed class OverlayCaptureWindowViewModel(OverlayViewModel owner) : OverlayWindowViewModel(owner)
{
    public override string Title => Localize(Strings.Overlay.Dock.Capture);
    public override string Glyph => "VideoCamera";
}
