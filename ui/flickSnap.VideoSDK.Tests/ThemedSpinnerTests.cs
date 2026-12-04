using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FlickSnap.UI.Controls;
using Xunit;

namespace FlickSnap.VideoSDK.Tests;

/// <summary>Typed entry in the properties bar's numeric field (the modern, Ursa-backed chrome):
/// what an emptied box and a typed "-0" commit.</summary>
[Collection(HeadlessApp.Collection)]
public class ThemedSpinnerTests
{
    private static (ThemedSpinner Spinner, TextBox Box, Window Host) Show(double value, double? emptyValue)
    {
        var spinner = new ThemedSpinner
        {
            IsModern = true,
            DisplayScale = 100,
            Min = 0,
            Max = 0.95,
            SpinAmount = 0.01,
            Suffix = "%",
            EmptyValue = emptyValue,
            Value = value,
        };
        var host = new Window { Width = 300, Height = 80 };
        host.Styles.Add(new Ursa.Themes.Semi.UrsaSemiTheme());
        // ControlThemes registers the spinners' templates into the first Application only, and
        // every headless test gets an app of its own: the window carries them instead
        foreach (var name in new[] { "CompactSpinner", "ThemedSpinner" })
        {
            var uri = new System.Uri($"avares://flickSnap/Controls/{name}.axaml");
            host.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(uri) { Source = uri });
        }
        host.Content = spinner;
        host.Show();
        Dispatcher.UIThread.RunJobs();
        host.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var box = spinner.GetVisualDescendants().OfType<TextBox>().First(t => t.IsEffectivelyVisible);
        Assert.True(box.Focus());
        return (spinner, box, host);
    }

    private static void Enter(Control control)
    {
        control.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void An_emptied_field_with_an_empty_value_commits_it_on_enter()
    {
        var (spinner, box, host) = Show(0.3, emptyValue: 0);
        try
        {
            box.Text = "";
            Enter(box);

            Assert.Equal(0, spinner.Value);
            Assert.Equal("0", box.Text);
        }
        finally
        {
            host.Close();
        }
    }

    [AvaloniaFact]
    public void An_emptied_field_without_one_keeps_its_value_and_shows_it_again()
    {
        var (spinner, box, host) = Show(0.3, emptyValue: null);
        try
        {
            // clearing the box to type a new number leaves it clear until it is committed
            box.Text = "";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("", box.Text);

            Enter(box);

            Assert.Equal(0.3, spinner.Value, 9);
            Assert.Equal("30", box.Text);
        }
        finally
        {
            host.Close();
        }
    }

    [AvaloniaFact]
    public void A_typed_negative_zero_is_plain_zero_and_a_later_zero_shows_as_such()
    {
        var (spinner, box, host) = Show(0.3, emptyValue: 0);
        try
        {
            box.Text = "-0";
            Enter(box);

            Assert.Equal(0, spinner.Value);
            Assert.False(double.IsNegative(spinner.Value));
            Assert.Equal("0", box.Text);

            box.Text = "0";
            Enter(box);
            Assert.Equal("0", box.Text);
        }
        finally
        {
            host.Close();
        }
    }
}
