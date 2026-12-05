using System;
using System.Windows.Markup;

namespace TokenGauge.Controls;

/// <summary>XAML: Text="{c:T Limites}".</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension : MarkupExtension
{
    public TExtension() { }
    public TExtension(string text) => Text = text;
    [ConstructorArgument("text")] public string Text { get; set; } = "";
    public override object ProvideValue(IServiceProvider serviceProvider) => TokenGauge.Loc.T(Text);
}
