using System.Collections.ObjectModel;
using CANDesk.Core.MessageDb;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CANDesk.App;

public sealed partial class TxJobRow : ObservableObject
{
    public TxJobRow(string id, string name, string period, string dlc, string payload, bool isEnabled, bool autoCounter, bool e2eCrc, bool isExtended = false)
    {
        _id = id;
        Name = name;
        _period = period;
        Dlc = dlc;
        _payload = payload;
        _isEnabled = isEnabled;
        _autoCounter = autoCounter;
        _e2eCrc = e2eCrc;
        _isExtended = isExtended || IdImpliesExtended(id);
    }

    public string Name { get; }
    public string Dlc { get; }

    /// <summary>The DBC message this job was created from, if any. Null for freeform hex-only jobs.</summary>
    public DbcMessage? Message { get; init; }

    /// <summary>Editable per-signal values for <see cref="Message"/>; empty for freeform jobs.</summary>
    public ObservableCollection<TxSignalEditRow> Signals { get; } = [];

    /// <summary>Set while a <see cref="TxSignalEditRow"/> is re-encoding <see cref="Payload"/> from a
    /// physical value change, so <see cref="OnPayloadChanged"/> does not redundantly decode it back.</summary>
    internal bool IsSyncingFromSignalEdit { get; set; }

    [ObservableProperty] private string _id;
    [ObservableProperty] private string _payload;
    [ObservableProperty] private string _period;
    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private bool _isTriggered;

    /// <summary>29-bit extended CAN ID vs. the default 11-bit standard ID. Must be set correctly for
    /// <see cref="Id"/> to go out on the wire as intended — the HAL layer trusts this flag rather
    /// than inferring frame type from the ID's numeric value. Auto-promoted to true whenever
    /// <see cref="Id"/> is edited to a value above the 11-bit range (see <see cref="OnIdChanged"/>);
    /// never auto-demoted back to false, since a small numeric id sent as extended is unusual but
    /// legal, and could be a deliberate choice.</summary>
    [ObservableProperty] private bool _isExtended;
    [ObservableProperty] private bool _isFd = true;
    [ObservableProperty] private bool _bitRateSwitch = true;

    partial void OnIdChanged(string value)
    {
        if (IdImpliesExtended(value))
        {
            IsExtended = true;
        }
    }

    private static bool IdImpliesExtended(string id)
    {
        var trimmed = id.Trim();
        var hexText = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        return uint.TryParse(hexText, System.Globalization.NumberStyles.HexNumber, null, out var value) && value > 0x7FF;
    }

    /// <summary>Whether this job's per-signal value editor is expanded in the Transmit list.
    /// Defaults to collapsed so batch-registered frames stay compact until expanded.</summary>
    [ObservableProperty] private bool _isSignalsExpanded;
    [ObservableProperty] private bool _autoCounter;
    [ObservableProperty] private bool _e2eCrc;
    [ObservableProperty] private string _triggerId = "0x7E0";
    [ObservableProperty] private string _triggerMask = "0x7FF";
    [ObservableProperty] private string _triggerPayloadPattern = "";
    [ObservableProperty] private string _responseDelayMs = "10";
    [ObservableProperty] private string _repeatCountText = "";

    partial void OnPayloadChanged(string value)
    {
        if (IsSyncingFromSignalEdit || Message is null || Signals.Count == 0) return;

        byte[] bytes;
        try
        {
            bytes = Convert.FromHexString(value.Replace(" ", string.Empty, StringComparison.Ordinal));
        }
        catch (FormatException)
        {
            return;
        }

        foreach (var signal in Signals)
        {
            signal.RefreshFromPayload(bytes);
        }
    }
}

/// <summary>
/// Edits one signal's physical value for a <see cref="TxJobRow"/>. Changing the value re-encodes
/// just that signal's bits into the job's hex payload via <see cref="CANDesk.Core.Dispatch.SignalEncoder"/>,
/// leaving every other byte untouched so multiple signals in the same message compose correctly.
/// </summary>
public sealed partial class TxSignalEditRow : ObservableObject
{
    private readonly TxJobRow _job;
    private readonly DbcSignal _signal;

    public TxSignalEditRow(TxJobRow job, DbcSignal signal, double initialValue)
    {
        _job = job;
        _signal = signal;
        _valueText = initialValue.ToString("0.###");
    }

    public string DisplayName => string.IsNullOrEmpty(_signal.Unit) ? _signal.Name : $"{_signal.Name} ({_signal.Unit})";
    public string RangeText => $"Min: {_signal.Minimum?.ToString() ?? "—"}   Max: {_signal.Maximum?.ToString() ?? "—"}";

    private bool _isSyncingFromPayload;

    [ObservableProperty] private string _valueText;

    /// <summary>Re-reads this signal's physical value from a freshly-edited raw payload, without
    /// re-triggering the encode path back into <see cref="TxJobRow.Payload"/>.</summary>
    internal void RefreshFromPayload(byte[] payload)
    {
        double physicalValue;
        try
        {
            physicalValue = CANDesk.Core.Dispatch.SignalDecoder.DecodeValue(payload, _signal);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        _isSyncingFromPayload = true;
        try
        {
            ValueText = physicalValue.ToString("0.###");
        }
        finally
        {
            _isSyncingFromPayload = false;
        }
    }

    partial void OnValueTextChanged(string value)
    {
        if (_isSyncingFromPayload || !double.TryParse(value, out var physicalValue)) return;

        byte[] bytes;
        try
        {
            bytes = Convert.FromHexString(_job.Payload.Replace(" ", string.Empty, StringComparison.Ordinal));
        }
        catch (FormatException)
        {
            return;
        }

        try
        {
            CANDesk.Core.Dispatch.SignalEncoder.Encode(bytes, _signal, physicalValue);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        _job.IsSyncingFromSignalEdit = true;
        try
        {
            _job.Payload = string.Join(' ', bytes.Select(b => b.ToString("X2")));
        }
        finally
        {
            _job.IsSyncingFromSignalEdit = false;
        }
    }
}
