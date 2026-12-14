using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Mda.App;

public sealed partial class EditorAnimationInspector : UserControl
{
    public EditorAnimationInspector() => AvaloniaXamlLoader.Load(this);
}
