using System.Windows.Markup;
using DbDServerGuard.Core;

namespace DbDServerGuard.App.Localization;

/// <summary>XAML の文言を訳す。例: Text="{l:Tr 'すべて解除'}"。言語は画面を作った時点で決まる。</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TrExtension : MarkupExtension
{
    public TrExtension(string source) => Source = source;

    [ConstructorArgument("source")]
    public string Source { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider) => L.T(Source);
}

/// <summary>表示言語に合うフォント。</summary>
[MarkupExtensionReturnType(typeof(System.Windows.Media.FontFamily))]
public sealed class UiFontExtension : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new System.Windows.Media.FontFamily(L.Current.Language.UiFontFamily);
}
