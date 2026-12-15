using Avalonia.Markup.Xaml;
using Downbender.Core;

namespace Downbender;

/// <summary>
/// A translated text in .axaml: Text="{l:Tr Language}", or Text="{l:Tr 'Show, then hide'}" when
/// the English text holds a comma. See <see cref="Tr"/>.
/// </summary>
public sealed class TrExtension(string text) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => Tr.T(text);
}
