using System;
using System.Windows.Markup;

namespace SDRCrew.Desktop.Infrastructure
{
    /// <summary>
    /// A text in XAML in the chosen language, like Loc.T(it, en) in code:
    /// <c>Text="{loc:T It='Cerca', En='Search'}"</c> with <c>xmlns:loc="clr-namespace:SDRCrew.Desktop.Infrastructure"</c>.
    /// Italian and English are written here; every other language comes from the translation table of the English text
    /// (tools/i18n finds these texts in the .xaml files). Inside the quotes write \' for an apostrophe and \\ for a backslash.
    /// </summary>
    [MarkupExtensionReturnType(typeof(string))]
    public sealed class TExtension : MarkupExtension
    {
        public string It { get; set; } = "";
        public string En { get; set; } = "";

        public TExtension() { }
        public TExtension(string it, string en) { It = it; En = en; }

        public override object ProvideValue(IServiceProvider serviceProvider) => SDRCrew.Web.Loc.T(It, En);
    }
}
