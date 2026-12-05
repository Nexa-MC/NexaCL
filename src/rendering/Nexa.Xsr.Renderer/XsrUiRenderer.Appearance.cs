namespace Nexa.Xsr.Renderer;

public sealed partial class XsrUiRenderer
{
    private XsrUiColorScheme _colorScheme;

    /// <summary>Render-thread palette projection. Changing it preserves the original tree tokens and geometry.</summary>
    public XsrUiColorScheme ColorScheme
    {
        get => _colorScheme;
        set
        {
            if (value.Accent is not (XsrUiAccent.Blue or XsrUiAccent.Purple or XsrUiAccent.Green or XsrUiAccent.Orange or XsrUiAccent.Teal))
                throw new ArgumentOutOfRangeException(nameof(value));
            if (_colorScheme == value) return;
            _colorScheme = value;
            if (_root.IsAssigned && _tree.IsAlive(_root)) _tree.MarkDirty(_root, XsrUiDirtyKinds.Paint);
        }
    }

    private XsrUiVisualStyleSnapshot ProjectStyle(XsrUiEntityId entity, XsrUiVisualStyleSnapshot source)
    {
        XsrUiVisualStyleSnapshot projected = _colorScheme.Project(source);
        return _tree.GetComponent<XsrUiSemantic>(entity)?.Role == XsrUiSemanticRole.TitleBar
            ? projected with { Background = _colorScheme.TitleBar(projected.Background) }
            : projected;
    }

    private IReadOnlyList<XsrUiTextRun>? ProjectTextRuns(IReadOnlyList<XsrUiTextRun>? source)
    {
        if (source is null || source.Count == 0 || _colorScheme == default) return source;
        return Array.AsReadOnly(source.Select(run => run with { Foreground = _colorScheme.Foreground(run.Foreground) }).ToArray());
    }
}
