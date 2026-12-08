using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using LANCommander.Launcher.Input;
using Microsoft.Extensions.DependencyInjection;

namespace LANCommander.Launcher.Controls.BigScreen;

/// <summary>
/// A gamepad button as the controller in hand labels it: a circle with "A" or "✕", or a pill with
/// "MENU" or "OPTIONS". It follows <see cref="IControllerService.PromptFamily"/>, so the glyphs change
/// as soon as someone picks up a different pad.
/// </summary>
public class ButtonGlyph : Border
{
    public static readonly StyledProperty<GamepadButton> ButtonProperty =
        AvaloniaProperty.Register<ButtonGlyph, GamepadButton>(nameof(Button));

    /// <summary>Overrides the family, for fixtures and the Controllers page's preview. Null follows the controllers.</summary>
    public static readonly StyledProperty<ControllerFamily?> FamilyProperty =
        AvaloniaProperty.Register<ButtonGlyph, ControllerFamily?>(nameof(Family));

    public static readonly StyledProperty<double> SizeProperty =
        AvaloniaProperty.Register<ButtonGlyph, double>(nameof(Size), 34);

    public static readonly StyledProperty<double> GlyphFontSizeProperty =
        AvaloniaProperty.Register<ButtonGlyph, double>(nameof(GlyphFontSize), 16);

    public static readonly StyledProperty<double> WordFontSizeProperty =
        AvaloniaProperty.Register<ButtonGlyph, double>(nameof(WordFontSize), 14);

    /// <summary>The family new glyphs draw with before anything is attached, so a fixture can pin it.</summary>
    public static ControllerFamily? DefaultFamily { get; set; }

    private readonly TextBlock _label;
    private IControllerService? _controllers;

    static ButtonGlyph()
    {
        AffectsMeasure<ButtonGlyph>(ButtonProperty, FamilyProperty, SizeProperty);
    }

    public ButtonGlyph()
    {
        _label = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeight.Bold,
        };

        Child = _label;
        Classes.Add("ButtonGlyph");
    }

    public GamepadButton Button
    {
        get => GetValue(ButtonProperty);
        set => SetValue(ButtonProperty, value);
    }

    public ControllerFamily? Family
    {
        get => GetValue(FamilyProperty);
        set => SetValue(FamilyProperty, value);
    }

    public double Size
    {
        get => GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    public double GlyphFontSize
    {
        get => GetValue(GlyphFontSizeProperty);
        set => SetValue(GlyphFontSizeProperty, value);
    }

    public double WordFontSize
    {
        get => GetValue(WordFontSizeProperty);
        set => SetValue(WordFontSizeProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _controllers = App.Services?.GetService<IControllerService>();

        if (_controllers != null)
            _controllers.PromptFamilyChanged += OnPromptFamilyChanged;

        Update();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);

        if (_controllers != null)
            _controllers.PromptFamilyChanged -= OnPromptFamilyChanged;

        _controllers = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ButtonProperty || change.Property == FamilyProperty || change.Property == SizeProperty
            || change.Property == GlyphFontSizeProperty || change.Property == WordFontSizeProperty)
            Update();
    }

    private void OnPromptFamilyChanged(object? sender, EventArgs e) => Update();

    private void Update()
    {
        var family = Family ?? DefaultFamily ?? _controllers?.PromptFamily ?? ControllerFamily.Xbox;
        var label = ButtonGlyphs.Label(family, Button);
        var wide = ButtonGlyphs.IsWide(family, Button);

        _label.Text = label;
        _label.FontSize = wide ? WordFontSize : GlyphFontSize;

        Height = Size;
        MinWidth = Size;
        Width = wide ? double.NaN : Size;
        Padding = wide ? new Thickness(Size * 0.38, 0) : default;
        CornerRadius = new CornerRadius(Size / 2);
    }
}
