using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AgentSwitcher.Core;

namespace AgentSwitcher.Tests;

public class ComboBoxThemeTests
{
    [Theory]
    [InlineData("Dark", "Ask every time")]
    [InlineData("Light", "Спрашивать каждый раз")]
    public async Task SelectionUsesThemeColorsAndChevronIsCentered(string theme, string label)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                CheckSelection(theme, label);
                result.SetResult();
            }
            catch (Exception ex)
            {
                result.SetException(ex);
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await result.Task;
    }

    private static void CheckSelection(string theme, string label)
    {
        var host = new StackPanel();
        foreach (var name in new[] { theme, "Controls" })
        {
            host.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"/AgentSwitcher;component/Themes/{name}.xaml", UriKind.Relative)
            });
        }

        var combo = new ComboBox
        {
            DisplayMemberPath = "Value",
            SelectedValuePath = "Key",
            ItemsSource = new[] { new KeyValuePair<WindowCloseAction, string>(WindowCloseAction.Ask, label) },
            SelectedValue = WindowCloseAction.Ask
        };
        var selected = new ComboBoxItem { Content = label, IsSelected = true };
        host.Children.Add(combo);
        host.Children.Add(selected);
        host.Measure(new Size(320, 200));
        host.Arrange(new Rect(0, 0, 320, host.DesiredSize.Height));
        host.UpdateLayout();

        var text = Assert.Single(FindText(combo));
        Assert.Equal(label, text.Text);
        Assert.Equal(((SolidColorBrush)host.FindResource("TextBrush")).Color,
            Assert.IsType<SolidColorBrush>(text.Foreground).Color);
        Assert.Equal(Colors.White, Assert.IsType<SolidColorBrush>(Assert.Single(FindText(selected)).Foreground).Color);

        var arrow = Assert.IsType<System.Windows.Shapes.Path>(combo.Template.FindName("Chevron", combo));
        var center = arrow.TranslatePoint(new Point(arrow.ActualWidth / 2, arrow.ActualHeight / 2), combo);
        Assert.InRange(Math.Abs(center.Y - combo.ActualHeight / 2), 0, 1);
        Assert.InRange(combo.ActualWidth - center.X, 16, 24);
    }

    private static IEnumerable<TextBlock> FindText(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); ++i)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is TextBlock text)
                yield return text;
            foreach (var nested in FindText(child))
                yield return nested;
        }
    }
}
