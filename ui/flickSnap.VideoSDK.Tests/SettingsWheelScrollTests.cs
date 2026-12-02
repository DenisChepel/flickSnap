using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using FlickSnap.UI.Controls;
using Xunit;

namespace FlickSnap.VideoSDK.Tests;

[Collection(HeadlessApp.Collection)]
public class SettingsWheelScrollTests
{
    [AvaloniaFact]
    public void Wheel_scrolls_settings_instead_of_spinning_a_number_or_changing_a_choice()
    {
        var number = new ScrollableUrsaSpinner { Height = 32, Value = 30, Step = 1 };
        var combo = new ComboBox { Height = 32, ItemsSource = new[] { "A", "B", "C" }, SelectedIndex = 1 };
        var host = new StackPanel { Children = { number, combo, new Border { Height = 800 } } };
        var scroller = new FadeEdgeScrollViewer { Content = host, ScrollOverInputFields = true };
        var window = new Window { Width = 400, Height = 300, Content = scroller };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var pointer = new Pointer(1, PointerType.Mouse, true);
            number.RaiseEvent(new PointerWheelEventArgs(number, pointer, window, new Point(10, 16), 0,
                new PointerPointProperties(), KeyModifiers.None, new Vector(0, -1)));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(30, number.Value);
            Assert.Equal(50, scroller.Offset.Y);

            scroller.Offset = default;
            Dispatcher.UIThread.RunJobs();
            combo.Focus();
            var point = combo.TranslatePoint(new Point(12, 16), window).Value;
            window.MouseWheel(point, new Vector(0, -1), RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, combo.SelectedIndex);
            Assert.Equal(50, scroller.Offset.Y);
        }
        finally
        {
            window.Close();
        }
    }
}
