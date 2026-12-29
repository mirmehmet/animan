using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AniMan.Controls;
using AniMan.ViewModels.Library;
using AniMan.Views.Library;

namespace AniMan.ViewModelTests;

public class LibraryVirtualizationTests
{
    [Fact]
    public Task Covers_LoadVisibleFirst_AndReleaseDistantCards() => ViewModelTest.Run(async () =>
    {
        var calls = new List<string>();
        var covers = new LibraryCovers((path, width) =>
        {
            calls.Add(path);
            return Task.FromResult<BitmapImage?>(new BitmapImage());
        });
        var cards = Enumerable.Range(0, 10).Select(i => new LibraryCardViewModel { CoverLocalPath = $"{i}" }).ToArray();
        await covers.UpdateAsync(cards, CardRange.Calculate(10, 2, 100, 200, 100), 150);
        calls.Should().Equal("4", "5", "6", "7", "2", "3");
        await covers.UpdateAsync(cards, CardRange.Calculate(10, 2, 100, 400, 100), 150);
        calls.Skip(6).Should().Equal("8", "9");
        cards.Take(6).Should().OnlyContain(c => c.CoverImage == null);
        cards.Skip(6).Should().OnlyContain(c => c.CoverImage != null);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Covers_DiscardStaleDecodeAfterFilterOrResize(bool filter) => ViewModelTest.Run(async () =>
    {
        var gate = new TaskCompletionSource<BitmapImage?>();
        var fresh = new BitmapImage();
        var calls = new List<string>();
        var covers = new LibraryCovers((path, width) =>
        {
            calls.Add($"{path}-{width}");
            return calls.Count == 1 ? gate.Task : Task.FromResult<BitmapImage?>(fresh);
        });
        var first = new LibraryCardViewModel { CoverLocalPath = "first" };
        var next = new LibraryCardViewModel { CoverLocalPath = "next" };
        var current = filter ? next : first;
        var assigned = new List<BitmapImage?>();
        first.PropertyChanged += (_, _) => assigned.Add(first.CoverImage);
        var pending = covers.UpdateAsync([first, next], new(0, 0, 1, 2), 150);
        var latest = covers.UpdateAsync([current], new(0, 0, 1, 1), filter ? 150 : 200);
        var stale = new BitmapImage();
        gate.SetResult(stale);
        await Task.WhenAll(pending, latest);
        calls.Should().Equal("first-150", filter ? "next-150" : "first-200");
        assigned.Should().NotContain(stale);
        current.CoverImage.Should().BeSameAs(fresh);
    });

    [Fact]
    public Task Panel_RecyclesRows_AndTracksCollectionChanges() => ViewModelTest.Run(() =>
    {
        var list = (ItemsControl)XamlReader.Parse("""
            <ItemsControl xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                          xmlns:c="clr-namespace:AniMan.Controls;assembly=AniMan"
                          VirtualizingPanel.VirtualizationMode="Recycling">
                <ItemsControl.Template>
                    <ControlTemplate TargetType="ItemsControl">
                        <ScrollViewer CanContentScroll="True" VerticalScrollBarVisibility="Hidden">
                            <ItemsPresenter/>
                        </ScrollViewer>
                    </ControlTemplate>
                </ItemsControl.Template>
                <ItemsControl.ItemsPanel>
                    <ItemsPanelTemplate><c:JustifiedWrapPanel/></ItemsPanelTemplate>
                </ItemsControl.ItemsPanel>
                <ItemsControl.ItemTemplate>
                    <DataTemplate><Border Width="150" Height="200"/></DataTemplate>
                </ItemsControl.ItemTemplate>
            </ItemsControl>
            """);
        var items = new ObservableCollection<int>(Enumerable.Range(0, 2500));
        list.ItemsSource = items;
        void Layout(double width = 800)
        {
            list.Measure(new Size(width, 500));
            list.Arrange(new Rect(0, 0, width, 500));
            list.UpdateLayout();
        }

        Layout();
        var panel = FindPanel(list)!;
        panel.ScrollOwner.Should().NotBeNull();
        panel.Children.Count.Should().Be(20);
        var lastColumn = (FrameworkElement)panel.Children[4];
        lastColumn.ActualWidth.Should().Be(150);
        lastColumn.TranslatePoint(new Point(), panel).X.Should().Be(650);
        var buffer = (FrameworkElement)panel.Children[15];
        panel.MakeVisible(buffer, new Rect(buffer.RenderSize));
        Layout();
        panel.VerticalOffset.Should().Be(348);
        panel.SetVerticalOffset(2160);
        Layout();
        panel.Children.Count.Should().Be(25);
        for (int i = 0; i < 10; i++)
        {
            panel.PageDown();
            Layout();
            panel.PageUp();
            Layout();
        }
        panel.VerticalOffset.Should().Be(2160);
        panel.Children.Cast<FrameworkElement>().Select(c => c.DataContext)
            .Should().Equal(items.Skip(45).Take(25).Cast<object>());
        Layout(650);
        list.ItemContainerGenerator.ContainerFromIndex(50).Should().NotBeNull();
        panel.SetVerticalOffset(double.PositiveInfinity);
        Layout(650);
        ((FrameworkElement)panel.Children[^1]).DataContext.Should().Be(2499);
        panel.SetVerticalOffset(0);
        Layout();
        items.Move(0, 4);
        items.RemoveAt(1);
        items.Insert(3, 8000);
        items[2] = 9000;
        Layout();
        panel.Children.Cast<FrameworkElement>().Select(c => c.DataContext).Should().Equal(items.Take(20).Cast<object>());
        panel.PageDown();
        Layout();
        items.Clear();
        items.Add(42);
        Layout();
        panel.VerticalOffset.Should().Be(0);
        panel.Children.Count.Should().Be(1);
        ((FrameworkElement)panel.Children[0]).DataContext.Should().Be(42);
        return Task.CompletedTask;
    });

    private static JustifiedWrapPanel? FindPanel(DependencyObject parent)
    {
        if (parent is JustifiedWrapPanel panel) return panel;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindPanel(VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
        return null;
    }
}
