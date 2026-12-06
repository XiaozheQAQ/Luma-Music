using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace winuitest;

public sealed partial class MainWindow
{
    private bool _settingsReady;
    private bool _syncingLyricPreferences;

    private void InitializeSettingsPreferences()
    {
        SettingsVolumeSlider.Value = _player.Volume * 100;
        SettingsVolumeValue.Text = $"{_player.Volume * 100:0}%";
        SettingsTranslationSwitch.IsOn = _library.ShowLyricTranslation;
        SettingsRomanizationSwitch.IsOn = _library.ShowLyricRomanization;
        NowPlaying.UpdateLyricsDisplayOptions(_library.ShowLyricTranslation, _library.ShowLyricRomanization);
        _settingsReady = true;
    }

    private async Task PopulateSettingsAudioOutputsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var outputs = await _player.GetAudioOutputsAsync(cancellationToken);
            if (_closed) return;
            SettingsAudioOutputSelector.Items.Clear();
            SettingsAudioOutputSelector.Items.Add(new ComboBoxItem { Content = "系统默认", Tag = string.Empty });
            foreach (var output in outputs)
                SettingsAudioOutputSelector.Items.Add(new ComboBoxItem { Content = output.Name, Tag = output.Id });
            SettingsAudioOutputSelector.SelectedItem = SettingsAudioOutputSelector.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, _player.SelectedAudioOutputId, StringComparison.Ordinal))
                ?? SettingsAudioOutputSelector.Items[0];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!_closed) ShowError("读取音频设备失败", error.Message);
        }
    }

    private async void SettingsAudioOutputSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_audioOutputReady || sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: string deviceId } }) return;
        try
        {
            await _player.SelectAudioOutputAsync(deviceId, _startupLifetime.Token);
            if (_closed) return;
            _library.AudioOutputDeviceId = _player.SelectedAudioOutputId;
            RefreshTray();
        }
        catch (OperationCanceledException) when (_startupLifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (_closed) return;
            ShowError("切换音频设备失败", error.Message);
            SettingsAudioOutputSelector.SelectedItem = SettingsAudioOutputSelector.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, _player.SelectedAudioOutputId, StringComparison.Ordinal));
        }
    }

    private void SettingsVolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        SettingsVolumeValue.Text = $"{e.NewValue:0}%";
        if (_settingsReady) VolumeSlider.Value = e.NewValue;
    }

    private void SettingsLyricOption_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_settingsReady || _syncingLyricPreferences) return;
        SetLyricsDisplayPreferences(SettingsTranslationSwitch.IsOn, SettingsRomanizationSwitch.IsOn);
    }

    private void NowPlaying_LyricsDisplayOptionsChanged(object? sender, EventArgs e) =>
        SetLyricsDisplayPreferences(NowPlaying.ShowLyricTranslation, NowPlaying.ShowLyricRomanization);

    private void SetLyricsDisplayPreferences(bool translation, bool romanization)
    {
        _library.ShowLyricTranslation = translation;
        _library.ShowLyricRomanization = romanization;
        _syncingLyricPreferences = true;
        SettingsTranslationSwitch.IsOn = translation;
        SettingsRomanizationSwitch.IsOn = romanization;
        _syncingLyricPreferences = false;
        NowPlaying.UpdateLyricsDisplayOptions(translation, romanization);
    }
}
