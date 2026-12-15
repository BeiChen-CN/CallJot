using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace CallJot.Plugins;

// The same resource keys are available to plugin views through StaticResource in XAML.
public static class PluginUi
{
    public static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
    public static Style Style(string key) => (Style)Application.Current.Resources[key];
}
