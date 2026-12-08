using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;

namespace Airhand.WinUI;

// A native menu row containing an editor, rather than a command. Pointer input
// belongs to that editor and must not invoke/dismiss the command menu item.
internal sealed class MenuFlyoutControlItem : MenuFlyoutItem
{
    private readonly Control editor;
    internal MenuFlyoutControlItem(FrameworkElement content, Control editor, string name)
    {
        this.editor = editor; Tag = content; Text = name;
        MinWidth = 0; MinHeight = 0; Padding = new Thickness(12, 8, 12, 8);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, name);
        Template = (ControlTemplate)XamlReader.Load("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="MenuFlyoutItem">
          <Border Padding="{TemplateBinding Padding}" Background="{TemplateBinding Background}">
            <ContentPresenter Content="{TemplateBinding Tag}" HorizontalAlignment="Stretch"/>
          </Border>
        </ControlTemplate>
        """);
    }
    protected override void OnPointerPressed(PointerRoutedEventArgs e) { e.Handled = true; }
    protected override void OnPointerReleased(PointerRoutedEventArgs e) { e.Handled = true; }
    protected override void OnTapped(TappedRoutedEventArgs e) { e.Handled = true; }
    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        if (e.Key is Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space)
        {
            editor.Focus(FocusState.Keyboard); e.Handled = true; return;
        }
        base.OnKeyDown(e);
    }
}
