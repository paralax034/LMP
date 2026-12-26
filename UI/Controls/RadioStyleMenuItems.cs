using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using LMP.Core.Youtube.Music;

namespace LMP.UI.Controls;

/// <summary>Builds native menu entries once per flyout, never per virtualized row or card.</summary>
public sealed class RadioStyleMenuItems : MarkupExtension
{
    public required CompiledBinding Command { get; set; }
    public CompiledBinding? DefaultCommand { get; set; }
    public required CompiledBinding ShowAuthenticated { get; set; }

    public override Control[] ProvideValue(IServiceProvider serviceProvider)
    {
        var styles = YtmRadioFilterCatalog.StartMenu;
        var items = new Control[styles.Length + 2];
        items[0] = Create("Radio_Style_Default", DefaultCommand ?? Command);
        items[1] = new Separator { Classes = { "menu-separator" } };
        for (int i = 0; i < styles.Length; i++)
        {
            var token = styles[i];
            var item = Create(token.LocalizationKey!, Command);
            item.CommandParameter = token.Code;
            if (token.RequiresAuth)
                item.Bind(Visual.IsVisibleProperty, ShowAuthenticated);
            items[i + 2] = item;
        }
        return items;
    }

    private static LocalizedMenuItem Create(string key, CompiledBinding command)
    {
        var item = new LocalizedMenuItem(key);
        item.Bind(MenuItem.CommandProperty, command);
        return item;
    }

    private sealed class LocalizedMenuItem(string key) : MenuItem
    {
        protected override Type StyleKeyOverride => typeof(MenuItem);

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            UpdateLabel();
            LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
            base.OnDetachedFromVisualTree(e);
        }

        private void OnLanguageChanged(object? sender, string language)
        {
            if (Dispatcher.UIThread.CheckAccess()) UpdateLabel();
            else Dispatcher.UIThread.Post(UpdateLabel);
        }

        private void UpdateLabel() => Header = LocalizationService.Instance[key];
    }
}
