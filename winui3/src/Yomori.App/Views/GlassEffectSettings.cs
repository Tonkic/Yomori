// -*- coding: utf-8 -*-
using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Yomori.Services;

namespace Yomori.Views;

/// <summary>
/// 卡片与浮层亚克力毛玻璃浓度（0..100%）轻量级持久化与实时联动总线。
/// 独立存于 glass-ui.json，不改动 config.json schema 与会话代理契约；写盘走后台 400ms 去抖，零 UI 阻塞。
/// </summary>
internal static class GlassEffectSettings
{
    public const int DefaultLevel = 72;

    private static readonly object SyncGate = new();
    private static int _level = -1;
    private static Timer? _saveTimer;

    public static event Action<int>? LevelChanged;

    private static string SettingsPath => Path.Combine(AppPaths.BaseDir, "glass-ui.json");

    public static int Level
    {
        get
        {
            if (_level >= 0)
            {
                return _level;
            }

            lock (SyncGate)
            {
                if (_level < 0)
                {
                    _level = LoadFromDisk();
                }
                return _level;
            }
        }
    }

    public static string FormatBadge(int level) =>
        level <= 0 ? "纯实色" : $"{Math.Clamp(level, 0, 100)}%";

    public static void SetLevel(int level, bool persist = true)
    {
        var clamped = Math.Clamp(level, 0, 100);
        var current = Level;
        if (current == clamped)
        {
            if (persist)
            {
                ScheduleSave(clamped);
            }
            return;
        }

        _level = clamped;
        LevelChanged?.Invoke(clamped);

        if (persist)
        {
            ScheduleSave(clamped);
        }
    }

    public static void FlushSave()
    {
        lock (SyncGate)
        {
            if (_saveTimer is not null)
            {
                _saveTimer.Dispose();
                _saveTimer = null;
                WriteToDisk(Math.Clamp(_level < 0 ? DefaultLevel : _level, 0, 100));
            }
        }
    }

    private static int LoadFromDisk()
    {
        try
        {
            var path = SettingsPath;
            if (!File.Exists(path))
            {
                return DefaultLevel;
            }

            var json = File.ReadAllText(path, Encoding.UTF8);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("level", out var prop) &&
                prop.TryGetInt32(out var val))
            {
                return Math.Clamp(val, 0, 100);
            }
        }
        catch
        {
            // 配置损坏或不可读时安全回退默认值
        }

        return DefaultLevel;
    }

    private static void ScheduleSave(int level)
    {
        lock (SyncGate)
        {
            if (_saveTimer is null)
            {
                _saveTimer = new Timer(_ =>
                {
                    int snapshot;
                    lock (SyncGate)
                    {
                        snapshot = _level < 0 ? DefaultLevel : _level;
                        _saveTimer?.Dispose();
                        _saveTimer = null;
                    }
                    WriteToDisk(snapshot);
                }, null, 400, Timeout.Infinite);
            }
            else
            {
                _saveTimer.Change(400, Timeout.Infinite);
            }
        }
    }

    private static void WriteToDisk(int level)
    {
        try
        {
            var path = SettingsPath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var payload = $"{{\"level\":{Math.Clamp(level, 0, 100)}}}";
            File.WriteAllText(path, payload, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch
        {
            // 外观偏好落盘失败不影响主流程
        }
    }

    /// <summary>构建顶栏与任务编排页共用的实时毛玻璃调节浮层（拖动 60fps 零卡顿更新）。</summary>
    public static Flyout CreateTuningFlyout()
    {
        var syncing = false;

        var titleText = new TextBlock
        {
            Text = "卡片毛玻璃效果",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var valueBadge = new TextBlock
        {
            Text = FormatBadge(Level),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        if (Application.Current?.Resources.TryGetValue("YomoriUiAccentBrush", out var accentObj) == true &&
            accentObj is Brush accentBrush)
        {
            valueBadge.Foreground = accentBrush;
        }

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(titleText, 0);
        Grid.SetColumn(valueBadge, 1);
        headerGrid.Children.Add(titleText);
        headerGrid.Children.Add(valueBadge);

        var slider = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            StepFrequency = 1,
            Value = Level,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        slider.ValueChanged += (_, args) =>
        {
            if (syncing)
            {
                return;
            }
            var v = (int)Math.Round(args.NewValue);
            valueBadge.Text = FormatBadge(v);
            SetLevel(v, persist: true);
        };

        var presetsRow = new Grid { ColumnSpacing = 6 };
        (string Label, int Val)[] presets =
        {
            ("关闭", 0),
            ("柔和", 42),
            ("通透", 72),
            ("极透", 92),
        };

        for (var i = 0; i < presets.Length; i++)
        {
            presetsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var (label, presetVal) = presets[i];
            var btn = new Button
            {
                Content = label,
                FontSize = 11.5,
                Height = 28,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            btn.Click += (_, _) =>
            {
                syncing = true;
                slider.Value = presetVal;
                valueBadge.Text = FormatBadge(presetVal);
                syncing = false;
                SetLevel(presetVal, persist: true);
            };
            Grid.SetColumn(btn, i);
            presetsRow.Children.Add(btn);
        }

        var caption = new TextBlock
        {
            Text = "实时调节任务卡片与浮层的亚克力高斯磨砂通透度（0% 关闭模糊零开销）。",
            FontSize = 11.5,
            Opacity = 0.68,
            TextWrapping = TextWrapping.Wrap,
        };

        var root = new StackPanel
        {
            Width = 268,
            Spacing = 10,
        };
        root.Children.Add(headerGrid);
        root.Children.Add(slider);
        root.Children.Add(presetsRow);
        root.Children.Add(caption);

        void SyncExternal(int nextLevel)
        {
            syncing = true;
            slider.Value = nextLevel;
            valueBadge.Text = FormatBadge(nextLevel);
            syncing = false;
        }

        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
            Content = root,
        };
        flyout.Opened += (_, _) =>
        {
            SyncExternal(Level);
            LevelChanged -= SyncExternal;
            LevelChanged += SyncExternal;
        };
        flyout.Closed += (_, _) =>
        {
            LevelChanged -= SyncExternal;
            FlushSave();
        };

        return flyout;
    }
}
