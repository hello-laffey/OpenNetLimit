namespace OpenNetLimit.Service.API;

/// <summary>
/// The REST API listens only after an explicit opt-in via <c>onl api on</c> or Settings.
/// OPENNETLIMIT_API_DISABLED keeps it off whatever's saved.
/// </summary>
public sealed class RestApiSwitch
{
    private readonly string _onMarker;
    private readonly object _lock = new();
    private bool _savedOn;

    /// <summary>Cancelled once the API is turned off; a new one each time it's turned on.</summary>
    private CancellationTokenSource _whileOn = new();

    /// <summary>Done while it's on; a new one waits each time it's turned off.</summary>
    private TaskCompletionSource _turnedOn = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="onMarker">The opt-in file in the service's data folder.</param>
    /// <param name="offByEnvironment">OPENNETLIMIT_API_DISABLED is set.</param>
    /// <param name="mayLoad">Rejects markers planted by another account before the folder was secured.</param>
    public RestApiSwitch(string onMarker, bool offByEnvironment, Func<string, bool> mayLoad)
    {
        _onMarker = onMarker;
        OffByEnvironment = offByEnvironment;
        _savedOn = File.Exists(onMarker) && mayLoad(onMarker);
        if (On)
            _turnedOn.SetResult();
        else
            _whileOn.Cancel();
    }

    /// <summary>OPENNETLIMIT_API_DISABLED is set, so it's off whatever was saved.</summary>
    public bool OffByEnvironment { get; }

    public bool On
    {
        get
        {
            lock (_lock)
                return !OffByEnvironment && _savedOn;
        }
    }

    /// <summary>Cancelled once the API is turned off.</summary>
    public CancellationToken WhileOn
    {
        get
        {
            lock (_lock)
                return _whileOn.Token;
        }
    }

    /// <summary>Done once the API is on, right away when it already is.</summary>
    public Task WhenOnAsync(CancellationToken cancellationToken)
    {
        Task turnedOn;
        lock (_lock)
            turnedOn = _turnedOn.Task;
        return turnedOn.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Turns the API on or off from now on, and after restarts. Returns what to tell the user, or
    /// throws <see cref="InvalidOperationException"/> when that couldn't be saved, leaving it as it was.
    /// </summary>
    public string Set(bool on)
    {
        lock (_lock)
        {
            bool wasOn = !OffByEnvironment && _savedOn;
            try
            {
                if (on && (!_savedOn || !File.Exists(_onMarker)))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_onMarker)!);
                    using var marker = File.Open(_onMarker, FileMode.CreateNew, FileAccess.Write);
                }
                else if (!on && File.Exists(_onMarker))
                {
                    File.SetAttributes(_onMarker, FileAttributes.Normal);
                    File.Delete(_onMarker);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"couldn't save that: {ex.Message}", ex);
            }
            _savedOn = on;
            bool isOn = !OffByEnvironment && on;
            if (isOn && !wasOn)
            {
                _whileOn.Dispose();
                _whileOn = new CancellationTokenSource();
                _turnedOn.TrySetResult();
            }
            else if (!isOn && wasOn)
            {
                _whileOn.Cancel();
                _turnedOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        if (OffByEnvironment)
            return on
                ? "Saved. The REST API still stays off while OPENNETLIMIT_API_DISABLED is in the service's environment."
                : "The REST API is off, and stays off once OPENNETLIMIT_API_DISABLED is gone.";
        return on
            ? "The REST API is on."
            : "The REST API is off, and stays off after restarts. The app and onl go on over the local pipe.";
    }
}
