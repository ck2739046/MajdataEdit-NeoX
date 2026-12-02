using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using MajdataEdit_NeoX.ViewModels;
using System;

namespace MajdataEdit_NeoX.Views;

public partial class InspectorView : UserControl
{
    // ====== 显示态（one-way）======

    [GeneratedDirectProperty(DefaultBindingMode = BindingMode.OneWay)]
    public partial double DisplayTime { get; set; } = 0;

    [GeneratedDirectProperty(DefaultBindingMode = BindingMode.OneWay)]
    public partial int DisplayCombo { get; set; } = 1;

    [GeneratedDirectProperty(DefaultBindingMode = BindingMode.OneWay)]
    public partial bool IsConnected { get; set; } = true;

    [GeneratedDirectProperty(DefaultBindingMode = BindingMode.OneWay)]
    public partial int ActiveConnectionCount { get; set; }

    [GeneratedDirectProperty(DefaultBindingMode = BindingMode.OneWay)]
    public partial string? TapSpeedText { get; set; }

    [GeneratedDirectProperty(DefaultBindingMode = BindingMode.OneWay)]
    public partial string? TouchSpeedText { get; set; }




    // ====== 索引 / 元数据 ======

    [GeneratedDirectProperty(DefaultBindingMode = BindingMode.TwoWay)]
    public partial int SelectedDifficulty { get; set; }

    [GeneratedDirectProperty(DefaultBindingMode = BindingMode.TwoWay)]
    public partial string? Level { get; set; }

    [GeneratedDirectProperty(DefaultBindingMode = BindingMode.TwoWay)]
    public partial string? Designer { get; set; }

    [GeneratedDirectProperty(DefaultBindingMode = BindingMode.TwoWay)]
    public partial float Offset { get; set; }

    [GeneratedDirectProperty(DefaultBindingMode = BindingMode.TwoWay)]
    public partial float PvOffset { get; set; }




    // ====== 播放态 ======

    [GeneratedDirectProperty(DefaultBindingMode = BindingMode.TwoWay)]
    public partial float PlaybackSpeed { get; set; }

    [GeneratedDirectProperty(DefaultBindingMode = BindingMode.TwoWay)]
    public partial bool IsFollowCursor { get; set; }



    [GeneratedDirectProperty(DefaultBindingMode = BindingMode.TwoWay)]
    public partial bool IsWide { get; set; }



    public InspectorView()
    {
        InitializeComponent();

        // 两套布局各有一个 Offset/Speed 框；用 Tunnel 抢在 NumericUpDown 自带的
        // 滚轮逻辑之前，保证鼠标滚轮和触摸板按同一固定步进走。
        OffsetBox.AddHandler(InputElement.PointerWheelChangedEvent, Offset_PointerWheelChanged, RoutingStrategies.Tunnel);
        OffsetBoxWide.AddHandler(InputElement.PointerWheelChangedEvent, Offset_PointerWheelChanged, RoutingStrategies.Tunnel);
        PvOffsetBox.AddHandler(InputElement.PointerWheelChangedEvent, PvOffset_PointerWheelChanged, RoutingStrategies.Tunnel);
        PvOffsetBoxWide.AddHandler(InputElement.PointerWheelChangedEvent, PvOffset_PointerWheelChanged, RoutingStrategies.Tunnel);
        SpeedBox.AddHandler(InputElement.PointerWheelChangedEvent, Speed_PointerWheelChanged, RoutingStrategies.Tunnel);
        SpeedBoxWide.AddHandler(InputElement.PointerWheelChangedEvent, Speed_PointerWheelChanged, RoutingStrategies.Tunnel);
    }

    private void PvOffset_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        var direction = Math.Sign(e.Delta.Y);
        if (direction == 0) return;

        PvOffset = MathF.Round((PvOffset + direction * 0.005f) * 1000f) / 1000f;
        e.Handled = true;
    }

    private void Offset_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        var direction = Math.Sign(e.Delta.Y);
        if (direction == 0) return;

        // Neo 的步进是 0.005，这里按 1/1000 取整，避免 float 连续加减后显示成 0.005000001。
        Offset = MathF.Round((Offset + direction * 0.005f) * 1000f) / 1000f;
        e.Handled = true;
    }

    private void Speed_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        var direction = Math.Sign(e.Delta.Y);
        if (direction == 0) return;

        var speed = MathF.Round((PlaybackSpeed + direction * 0.1f) * 10f) / 10f;
        if (speed < 0.1f)
        {
            e.Handled = true;
            return;
        }

        PlaybackSpeed = speed;
        e.Handled = true;
    }

    private void SpeedText_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
            vm.OpenSettingsCommand.Execute(null);
        e.Handled = true;
    }

    private void TapSpeed_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (DataContext is MainViewModel vm)
            vm.AdjustTapSpeed(Math.Sign(e.Delta.Y));
        e.Handled = true;
    }

    private void TouchSpeed_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (DataContext is MainViewModel vm)
            vm.AdjustTouchSpeed(Math.Sign(e.Delta.Y));
        e.Handled = true;
    }

    private void ToggleWide(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        if (IsWide) IsWide = false;
        else IsWide = true;
    }
}