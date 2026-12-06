using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;

namespace winuitest.Services;

/// <summary>Colors an HMENU using documented owner-draw messages; USER32 still owns interaction.</summary>
internal sealed class TrayMenuAppearance : IDisposable
{
    private sealed class Entry : IDisposable
    {
        internal readonly nint Menu;
        internal readonly uint Position, Type;
        internal readonly uint Id;
        internal readonly nint Data = Marshal.AllocHGlobal(Marshal.SizeOf<TrayNative.AccessibleMenuInfo>());
        internal nint AccessibleText;
        internal string Text = "";

        internal Entry(nint menu, uint position, uint type, uint id, string text)
        {
            Menu = menu; Position = position; Type = type; Id = id;
            SetText(text);
        }

        internal void SetText(string text)
        {
            var name = text.Replace("&&", "&", StringComparison.Ordinal).Replace('\t', ' ');
            var memory = Marshal.StringToHGlobalUni(name);
            if (AccessibleText != 0) Marshal.FreeHGlobal(AccessibleText);
            AccessibleText = memory;
            Text = text;
            // MSAAMENUINFO is the first (and only) structure in itemData. Native
            // menu accessibility continues to expose names, states and actions.
            Marshal.StructureToPtr(new TrayNative.AccessibleMenuInfo
            {
                Signature = 0xAA0DF00D, TextLength = (uint)name.Length, Text = memory
            }, Data, false);
        }

        public void Dispose()
        {
            if (AccessibleText != 0) Marshal.FreeHGlobal(AccessibleText);
            Marshal.FreeHGlobal(Data);
        }
    }

    private readonly Dictionary<nint, Entry> _entries = new();
    private readonly double _scale;
    private readonly uint _text, _muted, _playingColor, _pausedColor;
    private nint _background, _hover, _line, _selectedBrush, _font, _boldFont, _iconFont;
    private nint _artworkBitmap;
    private readonly int _rowHeight;
    private bool _isPlaying;

    internal static bool IsHighContrast
    {
        get
        {
            var value = new TrayNative.HighContrast { Size = (uint)Marshal.SizeOf<TrayNative.HighContrast>() };
            return TrayNative.SystemParametersInfo(0x42, value.Size, ref value, 0) && (value.Flags & 1) != 0;
        }
    }

    internal TrayMenuAppearance(bool dark, uint dpi)
    {
        _scale = Math.Max(1, dpi) / 96d;
        _text = Color(dark ? 0xF5F5F7u : 0x242429u);
        _muted = Color(dark ? 0xA1A1AAu : 0x85858Du);
        _playingColor = Color(dark ? 0x51D69Au : 0x159A65u);
        _pausedColor = Color(dark ? 0x85858Du : 0x777780u);
        try
        {
            _background = Brush(dark ? 0x202024u : 0xFBFBFCu);
            _hover = Brush(dark ? 0x34343Au : 0xEFEFF2u);
            _line = Brush(dark ? 0x3A3A41u : 0xE1E1E5u);
            _selectedBrush = Brush(dark ? 0x55D69Eu : 0x169B68u);
            var font = new TrayNative.LogFont
            {
                Height = -Px(14), Weight = 400, CharacterSet = 1, Quality = 5, FaceName = "Microsoft YaHei UI"
            };
            _rowHeight = Math.Max(Px(34), Math.Abs(font.Height) + Px(12));
            _font = TrayNative.CreateFontIndirect(ref font);
            font.Weight = 600;
            _boldFont = TrayNative.CreateFontIndirect(ref font);
            var iconFont = new TrayNative.LogFont
            {
                Height = -Px(17), Weight = 400, CharacterSet = 1, FaceName = "Segoe MDL2 Assets"
            };
            _iconFont = TrayNative.CreateFontIndirect(ref iconFont);
            if (_font == 0 || _boldFont == 0 || _iconFont == 0) throw new Win32Exception();
        }
        catch { Dispose(); throw; }
    }

    internal void Attach(nint menu)
    {
        var background = new TrayNative.MenuInfo
        {
            Size = (uint)Marshal.SizeOf<TrayNative.MenuInfo>(), Mask = 0x2, Background = _background
        };
        if (!TrayNative.SetMenuInfo(menu, ref background)) throw new Win32Exception(Marshal.GetLastWin32Error());
        for (uint position = 0; position < TrayNative.GetMenuItemCount(menu); position++)
        {
            var info = new TrayNative.MenuItemInfo
            {
                Size = (uint)Marshal.SizeOf<TrayNative.MenuItemInfo>(), Mask = 0x100 | 0x40 | 0x4 | 0x2
            };
            if (!TrayNative.GetMenuItemInfo(menu, position, true, ref info)) throw new Win32Exception();
            var memory = Marshal.AllocHGlobal(checked((int)(info.TextLength + 1) * 2));
            try
            {
                info.Text = memory;
                info.TextLength++;
                if (!TrayNative.GetMenuItemInfo(menu, position, true, ref info)) throw new Win32Exception();
                var entry = new Entry(menu, position, info.Type, info.Id, Marshal.PtrToStringUni(memory) ?? "");
                _entries.Add(entry.Data, entry);
                info.Mask = 0x100 | 0x20;
                info.Type |= 0x100; // MFT_OWNERDRAW; retain separator/radio semantics.
                info.Data = (nuint)entry.Data;
                if (!TrayNative.SetMenuItemInfo(menu, position, true, ref info)) throw new Win32Exception(Marshal.GetLastWin32Error());
                if (info.Submenu != 0) Attach(info.Submenu);
            }
            finally { Marshal.FreeHGlobal(memory); }
        }
    }

    internal void ReleaseMenu(nint menu)
    {
        foreach (var entry in _entries.Values.Where(value => value.Menu == menu).ToArray())
        {
            _entries.Remove(entry.Data);
            entry.Dispose();
        }
    }

    internal void UpdateText(nint menu, uint id, string text)
    {
        var info = new TrayNative.MenuItemInfo { Size = (uint)Marshal.SizeOf<TrayNative.MenuItemInfo>(), Mask = 0x20 };
        if (TrayNative.GetMenuItemInfo(menu, id, false, ref info)
            && _entries.TryGetValue((nint)info.Data, out var entry) && entry.Text != text) entry.SetText(text);
    }

    internal void UpdateTextAtPosition(nint menu, uint position, string text)
    {
        var info = new TrayNative.MenuItemInfo { Size = (uint)Marshal.SizeOf<TrayNative.MenuItemInfo>(), Mask = 0x20 };
        if (TrayNative.GetMenuItemInfo(menu, position, true, ref info)
            && _entries.TryGetValue((nint)info.Data, out var entry) && entry.Text != text) entry.SetText(text);
    }

    internal bool HandleMessage(uint message, nint parameter)
    {
        if (parameter == 0) return false;
        if (message == 0x2C) // WM_MEASUREITEM
        {
            var item = Marshal.PtrToStructure<TrayNative.MeasureItem>(parameter);
            if (item.ControlType != 1 || !_entries.TryGetValue((nint)item.Data, out var entry)) return false;
            var header = entry.Id == uint.MaxValue;
            item.Height = (uint)(((entry.Type & 0x800) != 0) ? Px(11) : header ? Px(54) : _rowHeight);
            var dc = TrayNative.GetDC(0);
            if (dc == 0) return false;
            var saved = TrayNative.SaveDC(dc);
            try
            {
                var labelWidth = 0;
                var shortcutWidth = 0;
                if (header)
                {
                    var lines = entry.Text.Split('\n', 2);
                    TrayNative.SelectObject(dc, _boldFont);
                    TrayNative.GetTextExtentPoint32(dc, lines[0], lines[0].Length, out var title);
                    labelWidth = title.Width;
                    if (lines.Length > 1)
                    {
                        TrayNative.SelectObject(dc, _font);
                        TrayNative.GetTextExtentPoint32(dc, lines[1], lines[1].Length, out var subtitle);
                        labelWidth = Math.Max(labelWidth, subtitle.Width);
                    }
                }
                else
                {
                    TrayNative.SelectObject(dc, _boldFont); // Reserve enough width for the default command.
                    var parts = entry.Text.Replace("&&", "&", StringComparison.Ordinal).Split('\t', 2);
                    TrayNative.GetTextExtentPoint32(dc, parts[0], parts[0].Length, out var label);
                    labelWidth = label.Width;
                    if (parts.Length > 1)
                    {
                        TrayNative.GetTextExtentPoint32(dc, parts[1], parts[1].Length, out var shortcut);
                        shortcutWidth = shortcut.Width + Px(28);
                    }
                }
                item.Width = (uint)Math.Clamp(labelWidth + shortcutWidth + Px(78), Px(220), Px(340));
            }
            finally { TrayNative.RestoreDC(dc, saved); TrayNative.ReleaseDC(0, dc); }
            Marshal.StructureToPtr(item, parameter, false);
            return true;
        }
        if (message != 0x2B) return false; // WM_DRAWITEM
        var draw = Marshal.PtrToStructure<TrayNative.DrawItem>(parameter);
        if (draw.ControlType != 1 || !_entries.TryGetValue((nint)draw.Data, out var target)) return false;
        Draw(draw, target);
        return true;
    }

    private void Draw(TrayNative.DrawItem item, Entry entry)
    {
        var dc = item.Dc;
        var saved = TrayNative.SaveDC(dc);
        try
        {
            var bounds = item.Bounds;
            TrayNative.IntersectClipRect(dc, bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
            TrayNative.FillRect(dc, ref bounds, _background);
            if ((entry.Type & 0x800) != 0)
            {
                var y = (bounds.Top + bounds.Bottom) / 2;
                var line = new TrayNative.Rect(bounds.Left + Px(12), y, bounds.Right - Px(12), y + 1);
                TrayNative.FillRect(dc, ref line, _line);
                return;
            }
            if (entry.Id == uint.MaxValue)
            {
                DrawHeader(dc, bounds, entry);
                return;
            }
            var disabled = (item.State & (0x2 | 0x4)) != 0;
            if ((item.State & 1) != 0 && !disabled)
            {
                TrayNative.SelectObject(dc, TrayNative.GetStockObject(8)); // NULL_PEN
                TrayNative.SelectObject(dc, _hover);
                TrayNative.RoundRect(dc, bounds.Left + Px(5), bounds.Top + Px(2), bounds.Right - Px(5), bounds.Bottom - Px(2), Px(9), Px(9));
            }
            TrayNative.SetBkMode(dc, 1);
            TrayNative.SetTextColor(dc, disabled ? _muted : _text);
            TrayNative.SelectObject(dc, (item.State & 0x1000) != 0 ? _boldFont : _font);
            var textBounds = new TrayNative.Rect(bounds.Left + Px(42), bounds.Top, bounds.Right - Px(26), bounds.Bottom);
            var parts = entry.Text.Split('\t', 2);
            const uint textFormat = 0x20 | 0x4 | 0x8000; // SINGLELINE | VCENTER | END_ELLIPSIS
            if (parts.Length > 1)
            {
                TrayNative.GetTextExtentPoint32(dc, parts[1], parts[1].Length, out var shortcut);
                var shortcutBounds = textBounds;
                TrayNative.DrawText(dc, parts[1], parts[1].Length, ref shortcutBounds, textFormat | 0x2);
                textBounds.Right -= shortcut.Width + Px(22);
            }
            if ((item.State & 0x8) != 0)
            {
                var x = bounds.Left + Px(16);
                var y = (bounds.Top + bounds.Bottom) / 2;
                TrayNative.SelectObject(dc, TrayNative.GetStockObject(8));
                TrayNative.SelectObject(dc, _selectedBrush);
                TrayNative.Ellipse(dc, x - Px(3), y - Px(3), x + Px(3), y + Px(3));
            }
            else DrawIcon(dc, bounds, entry, disabled);
            TrayNative.SetTextColor(dc, disabled ? _muted : _text);
            TrayNative.DrawText(dc, parts[0], parts[0].Length, ref textBounds, textFormat);
            // USER32 supplies the submenu arrow and keeps its native placement.
        }
        finally { TrayNative.RestoreDC(dc, saved); }
    }

    private void DrawHeader(nint dc, TrayNative.Rect bounds, Entry entry)
    {
        var lines = entry.Text.Replace("&&", "&", StringComparison.Ordinal).Split('\n', 2);
        if (_artworkBitmap != 0)
        {
            var side = Px(38);
            var left = bounds.Left + Px(10);
            var top = bounds.Top + (bounds.Bottom - bounds.Top - side) / 2;
            DrawArtwork(dc, new TrayNative.Rect(left, top, left + side, top + side));
        }
        else
        {
            var iconBounds = new TrayNative.Rect(bounds.Left + Px(12), bounds.Top + Px(14), bounds.Left + Px(33), bounds.Top + Px(35));
            TrayNative.SelectObject(dc, _iconFont);
            TrayNative.SetTextColor(dc, _isPlaying ? _playingColor : _pausedColor);
            TrayNative.DrawText(dc, "\uE8D6", 1, ref iconBounds, 0x20 | 0x4 | 0x1);
        }

        TrayNative.SetBkMode(dc, 1);
        TrayNative.SetTextColor(dc, _text);
        TrayNative.SelectObject(dc, _boldFont);
        var title = new TrayNative.Rect(bounds.Left + Px(58), bounds.Top + Px(6), bounds.Right - Px(12), bounds.Top + Px(29));
        TrayNative.DrawText(dc, lines[0], lines[0].Length, ref title, 0x20 | 0x4 | 0x8000);
        if (lines.Length > 1)
        {
            TrayNative.SetTextColor(dc, _muted);
            TrayNative.SelectObject(dc, _font);
            var subtitle = new TrayNative.Rect(bounds.Left + Px(58), bounds.Top + Px(29), bounds.Right - Px(12), bounds.Bottom - Px(4));
            TrayNative.DrawText(dc, lines[1], lines[1].Length, ref subtitle, 0x20 | 0x4 | 0x8000);
        }
    }

    private void DrawArtwork(nint dc, TrayNative.Rect bounds)
    {
        var source = TrayNative.CreateCompatibleDC(dc);
        if (source == 0) return;
        var original = TrayNative.SelectObject(source, _artworkBitmap);
        if (original == 0 || original.ToInt64() == -1)
        {
            TrayNative.DeleteDC(source);
            return;
        }

        var saved = TrayNative.SaveDC(dc);
        var corner = TrayNative.CreateRoundRectRgn(bounds.Left, bounds.Top, bounds.Right + 1, bounds.Bottom + 1, Px(10), Px(10));
        try
        {
            if (corner != 0) TrayNative.SelectClipRgn(dc, corner);
            TrayNative.SetStretchBltMode(dc, 4); // HALFTONE
            TrayNative.StretchBlt(dc, bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top,
                source, 0, 0, 96, 96, 0x00CC0020); // SRCCOPY
        }
        finally
        {
            if (saved != 0) TrayNative.RestoreDC(dc, saved);
            if (corner != 0) TrayNative.DeleteObject(corner);
            TrayNative.SelectObject(source, original);
            TrayNative.DeleteDC(source);
        }
    }

    private void DrawIcon(nint dc, TrayNative.Rect bounds, Entry entry, bool disabled)
    {
        var glyph = entry.Id switch
        {
            100 => "\uE8A7",
            101 => entry.Text.StartsWith("暂停", StringComparison.Ordinal) ? "\uE769" : "\uE768",
            102 => "\uE892",
            103 => "\uE893",
            104 => "\uE8D6",
            105 => "\uE8F1",
            106 => "\uEB51",
            107 => "\uE713",
            108 => "\uE8BB",
            _ when entry.Text.StartsWith("输出设备", StringComparison.Ordinal) => "\uE767",
            _ => ""
        };
        if (glyph.Length == 0) return;
        var color = disabled ? _muted : IconColor(entry.Id, entry.Text);
        TrayNative.SetTextColor(dc, color);
        TrayNative.SelectObject(dc, _iconFont);
        var icon = new TrayNative.Rect(bounds.Left + Px(13), bounds.Top, bounds.Left + Px(33), bounds.Bottom);
        TrayNative.DrawText(dc, glyph, glyph.Length, ref icon, 0x20 | 0x4 | 0x1);
    }

    private static uint IconColor(uint id, string text) => Color(id switch
    {
        100 => 0x70A8FFu,
        101 => 0x55D69Eu,
        102 or 103 => 0x82A9FFu,
        104 => 0xE68EB6u,
        105 => 0xB499F5u,
        106 => 0xF17D89u,
        107 => 0xA4A7B2u,
        108 => 0xE47D7Du,
        _ when text.StartsWith("输出设备", StringComparison.Ordinal) => 0x54C7B5u,
        _ => 0xA1A1AAu
    });

    internal void SetPlaying(bool playing) => _isPlaying = playing;
    internal void SetArtwork(nint bitmap) => _artworkBitmap = bitmap;

    internal bool ApplyRoundedCorners(nint window)
    {
        if (!TrayNative.GetWindowRect(window, out var rectangle)) return false;
        var width = rectangle.Right - rectangle.Left;
        var height = rectangle.Bottom - rectangle.Top;
        if (width <= 0 || height <= 0) return false;
        var region = TrayNative.CreateRoundRectRgn(0, 0, width + 1, height + 1, Px(32), Px(32));
        if (region == 0) return false;
        if (TrayNative.SetWindowRgn(window, region, true) != 0) return true;
        TrayNative.DeleteObject(region);
        return false;
    }

    internal static string? GetWindowClassName(nint window)
    {
        var name = new System.Text.StringBuilder(64);
        return TrayNative.GetClassName(window, name, name.Capacity) > 0 ? name.ToString() : null;
    }

    private int Px(double value) => Math.Max(1, (int)Math.Round(value * _scale));
    private static uint Color(uint rgb) => ((rgb & 0xFF) << 16) | (rgb & 0xFF00) | (rgb >> 16);
    private static nint Brush(uint rgb)
    {
        var brush = TrayNative.CreateSolidBrush(Color(rgb));
        return brush != 0 ? brush : throw new Win32Exception();
    }

    public void Dispose()
    {
        foreach (var entry in _entries.Values) entry.Dispose();
        _entries.Clear();
        foreach (var value in new[] { _background, _hover, _line, _selectedBrush, _font, _boldFont, _iconFont })
            if (value != 0) TrayNative.DeleteObject(value);
        _background = _hover = _line = _selectedBrush = _font = _boldFont = _iconFont = 0;
    }
}
