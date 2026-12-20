using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DspUpdater;

/// <summary>되돌릴 수 없는 동작 확인: 동사형 버튼, 기본 포커스와 Esc는 안전한 쪽</summary>
public static class ConfirmDialog
{
    public static bool Show(Window owner, string title, string message, string dangerVerb, string safeVerb)
    {
        var w = new Window
        {
            Owner = owner,
            Title = title,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            FontFamily = owner.FontFamily,
            FontSize = 14,
        };
        bool result = false;
        var root = new StackPanel { Margin = new Thickness(24) };
        root.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });
        root.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 24) });

        var buttons = new Grid();
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // 위험 버튼은 왼쪽 끝, 안전 버튼은 오른쪽 끝으로 떨어뜨림
        // 되돌릴 수 없는 결정을 하는 창이라 다른 버튼(40)보다 크게 (44)
        var danger = new Button { Content = dangerVerb, MinHeight = 44, MinWidth = 120, Padding = new Thickness(16, 8, 16, 8) };
        var safe = new Button { Content = safeVerb, MinHeight = 44, MinWidth = 120, Padding = new Thickness(16, 8, 16, 8), IsDefault = true, IsCancel = true };
        safe.SetResourceReference(FrameworkElement.StyleProperty, "AccentButtonStyle");
        danger.Click += (_, _) => { result = true; w.Close(); };
        safe.Click += (_, _) => w.Close();
        Grid.SetColumn(safe, 2);
        buttons.Children.Add(danger);
        buttons.Children.Add(safe);
        root.Children.Add(buttons);
        w.Content = root;
        w.Loaded += (_, _) => Keyboard.Focus(safe);
        w.ShowDialog();
        return result;
    }
}
