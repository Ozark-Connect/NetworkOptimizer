namespace NetworkOptimizer.Web.Components.Layout;

/// <summary>
/// What the page on screen asks of the layout around it, cascaded by MainLayout. A component holds a request while it is
/// rendered and disposes it when it goes; MainLayout turns the requests into classes on the content column.
/// </summary>
public sealed class PageFrame(Action changed)
{
    private readonly Action _changed = changed;
    private int _wide;
    private int _backButton;

    /// <summary>The page takes up to 1920px on a desktop instead of the standard 1400px.</summary>
    public bool IsWide => _wide > 0;

    /// <summary>The page has a <see cref="PageBackButton"/>, so the layout may float its own copy in the gutter.</summary>
    public bool HasBackButton => _backButton > 0;

    /// <summary>Asks for the wide column until disposed.</summary>
    public IDisposable HoldWide() => new Hold(this, n => _wide += n);

    /// <summary>Says the page has a back button until disposed.</summary>
    public IDisposable HoldBackButton() => new Hold(this, n => _backButton += n);

    // Counted, not a flag: on a page change the new page can ask before the old one lets go.
    private sealed class Hold : IDisposable
    {
        private readonly PageFrame _frame;
        private readonly Action<int> _add;
        private bool _released;

        public Hold(PageFrame frame, Action<int> add)
        {
            _frame = frame;
            _add = add;
            Apply(1);
        }

        public void Dispose()
        {
            if (_released) return;
            _released = true;
            Apply(-1);
        }

        private void Apply(int by)
        {
            var before = (_frame.IsWide, _frame.HasBackButton);
            _add(by);
            if (before != (_frame.IsWide, _frame.HasBackButton)) _frame._changed();
        }
    }
}
