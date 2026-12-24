namespace Ubar3;

/// <summary>
/// Remembers which printer alert the user clicked away. The printer keeps reporting FINISH or FAILED
/// until the next print, so a cleared alert is shown as idle until a new print starts.
/// </summary>
public sealed class BambuAlert
{
    private string? _state, _error;

    public static bool IsAlert(BambuStatus st) => st.State is "FINISH" or "FAILED" || st.Error != null;

    public void Clear(BambuStatus st)
    {
        if (st.State is "FINISH" or "FAILED") _state = st.State;
        _error = st.Error;
    }

    public BambuStatus Apply(BambuStatus st)
    {
        if (!st.Online) return st; // a dropped connection must not bring a cleared alert back
        if (st.State is "RUNNING" or "PREPARE" or "PAUSE") _state = null;
        if (st.Error == null) _error = null;
        return st with
        {
            State = st.State == _state ? "IDLE" : st.State,
            Error = st.Error == _error ? null : st.Error,
        };
    }
}
