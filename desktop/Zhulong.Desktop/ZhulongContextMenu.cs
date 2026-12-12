using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;

namespace Zhulong.Desktop;

internal sealed class ZhulongContextMenu : ContextMenu
{
    static readonly ControlTemplate MenuTemplate = (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                         TargetType="{x:Type ContextMenu}">
            <Border Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                    BorderThickness="1" CornerRadius="9" Padding="5">
                <StackPanel IsItemsHost="True" KeyboardNavigation.DirectionalNavigation="Cycle"/>
            </Border>
        </ControlTemplate>
        """);

    // 只有含有子项的行才创建弹层。普通托盘菜单沿用轻量模板。
    static readonly ControlTemplate RowTemplate = Row("");
    static readonly ControlTemplate GroupTemplate = Row("""
        <TextBlock Grid.Column="2" Text="›" Margin="12,0,0,0"/>
        <Popup x:Name="PART_Popup" Placement="Right" Focusable="False" AllowsTransparency="True"
               PlacementTarget="{Binding RelativeSource={RelativeSource TemplatedParent}}"
               IsOpen="{Binding IsSubmenuOpen, RelativeSource={RelativeSource TemplatedParent}}">
            <Border Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                    BorderThickness="1" CornerRadius="9" Padding="5">
                <ScrollViewer VerticalScrollBarVisibility="Auto" MaxHeight="460" Focusable="False">
                    <StackPanel IsItemsHost="True" KeyboardNavigation.DirectionalNavigation="Cycle"/>
                </ScrollViewer>
            </Border>
        </Popup>
        """);

    static ControlTemplate Row(string submenu) => (ControlTemplate)XamlReader.Parse($$$"""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                         TargetType="{x:Type MenuItem}">
            <Border x:Name="Row" CornerRadius="5" Background="Transparent" Padding="9,4" MinHeight="28">
                <Grid>
                    <Grid.ColumnDefinitions>
                        <ColumnDefinition Width="18"/>
                        <ColumnDefinition Width="*"/>
                        <ColumnDefinition Width="Auto"/>
                    </Grid.ColumnDefinitions>
                    <TextBlock x:Name="Check" VerticalAlignment="Center" Text="✓" Visibility="Hidden" />
                    <ContentPresenter Grid.Column="1" ContentSource="Header" RecognizesAccessKey="False"
                                      VerticalAlignment="Center"/>
                    {{{submenu}}}
                </Grid>
            </Border>
            <ControlTemplate.Triggers>
                <Trigger Property="IsHighlighted" Value="True">
                    <Setter TargetName="Row" Property="Background" Value="{Binding BorderBrush, RelativeSource={RelativeSource TemplatedParent}}"/>
                </Trigger>
                <Trigger Property="IsKeyboardFocused" Value="True">
                    <Setter TargetName="Row" Property="Background" Value="{Binding BorderBrush, RelativeSource={RelativeSource TemplatedParent}}"/>
                </Trigger>
                <Trigger Property="IsChecked" Value="True">
                    <Setter TargetName="Check" Property="Visibility" Value="Visible"/>
                </Trigger>
                <Trigger Property="IsEnabled" Value="False">
                    <Setter TargetName="Row" Property="Opacity" Value=".45"/>
                </Trigger>
            </ControlTemplate.Triggers>
        </ControlTemplate>
        """);
    readonly Style rowStyle;

    internal ZhulongContextMenu(bool night = true)
    {
        Background = Brush(night ? 0x222b28 : 0xf3f0e7);
        BorderBrush = Brush(night ? 0x475750 : 0xc6cabe);
        Foreground = Brush(night ? 0xe9eee6 : 0x253d34);
        var selected = Brush(night ? 0x35463d : 0xdce6d9);
        FontSize = 12;
        MinWidth = 146;
        SnapsToDevicePixels = UseLayoutRounding = true;
        Template = MenuTemplate;
        rowStyle = new Style(typeof(MenuItem))
        {
            Setters =
            {
                new Setter(TemplateProperty, RowTemplate),
                new Setter(BackgroundProperty, Background),
                new Setter(BorderBrushProperty, selected),
                new Setter(ForegroundProperty, Foreground),
                new Setter(FocusVisualStyleProperty, null)
            },
            Triggers =
            {
                new Trigger { Property = HasItemsProperty, Value = true, Setters = { new Setter(TemplateProperty, GroupTemplate) } }
            }
        };

        var line = new FrameworkElementFactory(typeof(Border));
        line.SetValue(Border.HeightProperty, 1d);
        line.SetValue(Border.MarginProperty, new Thickness(8, 4, 8, 4));
        line.SetValue(Border.BackgroundProperty, BorderBrush);
        Resources[typeof(Separator)] = new Style(typeof(Separator))
        {
            Setters = { new Setter(TemplateProperty, new ControlTemplate(typeof(Separator)) { VisualTree = line }) }
        };
    }

    internal MenuItem Add(string caption, Action? execute, bool isChecked = false, MenuItem? parent = null)
    {
        var item = new MenuItem { Header = caption, IsChecked = isChecked, Style = rowStyle };
        if (execute is not null) item.Click += (_, _) => execute();
        (parent?.Items ?? Items).Add(item);
        return item;
    }

    internal void OpenAtPointer(UIElement? target = null)
    {
        PlacementTarget = target;
        Placement = PlacementMode.MousePoint;
        IsOpen = true;
    }

    static SolidColorBrush Brush(int rgb)
    {
        var value = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        value.Freeze();
        return value;
    }
}
