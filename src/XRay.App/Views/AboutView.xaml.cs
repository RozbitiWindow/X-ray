using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace XRay.App.Views;

public partial class AboutView : UserControl
{
    public AboutView() => InitializeComponent();

    private void OnOpenLink(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string address } ||
            !Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            DialogWindow.Show(Window.GetWindow(this), "Could not open link", "Windows could not open the web browser.", ex.Message,
                "OK", null, false, "");
        }
    }
}
