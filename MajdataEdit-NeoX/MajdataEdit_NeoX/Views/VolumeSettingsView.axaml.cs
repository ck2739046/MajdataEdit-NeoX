using Avalonia;
using Avalonia.Controls;
using Avalonia.PropertyGrid.Controls;
using MajdataEdit_NeoX.Models.Setting;
using System.Windows.Input;

namespace MajdataEdit_NeoX.Views;

public partial class VolumeSettingsView : UserControl
{
    [GeneratedDirectProperty(DefaultBindingMode = Avalonia.Data.BindingMode.TwoWay)]
    public partial MajVolumeSetting? VolumeSetting { get; set; }

    [GeneratedDirectProperty(DefaultBindingMode = Avalonia.Data.BindingMode.TwoWay)]
    public partial ICommand? SettingsChanged { get; set; }

    public VolumeSettingsView()
    {
        InitializeComponent();
    }

    private void PropertyGrid_CommandExecuted(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (e is not RoutedCommandExecutedEventArgs args) return;

        SettingsChanged?.Execute(args.Property.Name);
    }

    // 音量项标签不本地化：直接显示 DisplayName，绕过 LocalizationService。
    private void PropertyGrid_CustomNameBlock(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (e is not CustomNameBlockEventArgs args) return;

        args.CustomNameBlock = new TextBlock
        {
            Text = args.Context.Property.DisplayName,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
    }
}
