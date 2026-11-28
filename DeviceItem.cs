using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ScreenCast;

public enum DeviceState { Idle, Connecting, Casting }

/// <summary>Cartão de um dispositivo na lista.</summary>
public sealed class DeviceItem : INotifyPropertyChanged
{
    public DeviceItem(DlnaDevice device)
    {
        Device = device;
        if (device.IconUrl != null)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = device.IconUrl;
                bmp.DecodePixelWidth = 96;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                Icon = bmp;
            }
            catch { }
        }
    }

    public DlnaDevice Device { get; }
    public string Name => Device.Name;
    public string Details => string.Join("  ·  ", new[] { Device.Manufacturer, Device.Model, Device.Address.ToString() }
        .Where(s => !string.IsNullOrWhiteSpace(s)));
    public ImageSource? Icon { get; }
    public bool HasIcon => Icon != null;

    private DeviceState _state;
    public DeviceState State
    {
        get => _state;
        set { _state = value; Raise(); Raise(nameof(ActionText)); }
    }

    public string ActionText => State switch
    {
        DeviceState.Connecting => "A ligar…",
        DeviceState.Casting => "A transmitir",
        _ => "Transmitir",
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
