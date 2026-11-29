namespace NetworkOptimizer.Web.Services.ChangeControl;

/// <summary>A unified line diff (Myers) for the Compare YAML view, with context lines around each change.</summary>
public static class LineDiff
{
    // Cost grows with the number of changed lines, not the file size: the trace holds about MaxEdits² ints.
    private const int MaxEdits = 2000;

    /// <summary>Lines marked ' ', '-', or '+'; unchanged runs beyond the context collapse to "...".</summary>
    public static List<(char Kind, string Text)> Diff(IReadOnlyList<string> a, IReadOnlyList<string> b, int context = 3)
    {
        var all = Edits(a, b);

        var keep = new bool[all.Count];
        for (var i = 0; i < all.Count; i++)
            if (all[i].Item1 != ' ')
                for (var k = Math.Max(0, i - context); k <= Math.Min(all.Count - 1, (long)i + context); k++)
                    keep[k] = true;

        var result = new List<(char, string)>();
        var skipped = false;
        for (var i = 0; i < all.Count; i++)
        {
            if (keep[i]) { result.Add(all[i]); skipped = false; }
            else if (!skipped) { result.Add((' ', "...")); skipped = true; }
        }
        return result;
    }

    /// <summary>
    /// Every line of both files, in order. A full LCS table is O(n·m): a whole site's firewall policies
    /// (16k lines) did not fit, and the view showed every line removed and re-added for a few new rules.
    /// </summary>
    private static List<(char, string)> Edits(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        var pre = 0;
        while (pre < a.Count && pre < b.Count && a[pre] == b[pre]) pre++;
        var suf = 0;
        while (suf < a.Count - pre && suf < b.Count - pre && a[a.Count - 1 - suf] == b[b.Count - 1 - suf]) suf++;
        int n = a.Count - pre - suf, m = b.Count - pre - suf;

        var all = new List<(char, string)>(a.Count + b.Count);
        for (var i = 0; i < pre; i++) all.Add((' ', a[i]));
        var middle = Middle(a, b, pre, n, m);
        if (middle != null) all.AddRange(middle);
        else
        {
            for (var i = 0; i < n; i++) all.Add(('-', a[pre + i]));
            for (var i = 0; i < m; i++) all.Add(('+', b[pre + i]));
        }
        for (var i = a.Count - suf; i < a.Count; i++) all.Add((' ', a[i]));
        return DeletionsFirst(all);
    }

    /// <summary>Myers' shortest edit script for a[pre..pre+n] to b[pre..pre+m]; null past <see cref="MaxEdits"/>.</summary>
    private static List<(char, string)>? Middle(IReadOnlyList<string> a, IReadOnlyList<string> b, int pre, int n, int m)
    {
        if (n == 0 || m == 0) return null;
        var max = n + m;
        var off = max + 1;
        var v = new int[2 * max + 3];
        // trace[d] is v over k = -d..d before step d, enough to walk the path back.
        var trace = new List<int[]>();
        for (var d = 0; d <= Math.Min(max, MaxEdits); d++)
        {
            var snap = new int[2 * d + 1];
            Array.Copy(v, off - d, snap, 0, snap.Length);
            trace.Add(snap);
            for (var k = -d; k <= d; k += 2)
            {
                var x = k == -d || (k != d && v[off + k - 1] < v[off + k + 1]) ? v[off + k + 1] : v[off + k - 1] + 1;
                var y = x - k;
                while (x < n && y < m && a[pre + x] == b[pre + y]) { x++; y++; }
                v[off + k] = x;
                if (x >= n && y >= m) return Backtrack(a, b, pre, n, m, trace);
            }
        }
        return null;
    }

    private static List<(char, string)> Backtrack(IReadOnlyList<string> a, IReadOnlyList<string> b, int pre, int n, int m, List<int[]> trace)
    {
        var edits = new List<(char, string)>();
        int x = n, y = m;
        for (var d = trace.Count - 1; d > 0; d--)
        {
            var snap = trace[d];
            var k = x - y;
            var down = k == -d || (k != d && snap[k - 1 + d] < snap[k + 1 + d]);
            var prevK = down ? k + 1 : k - 1;
            var prevX = snap[prevK + d];
            var prevY = prevX - prevK;
            var midX = down ? prevX : prevX + 1;
            while (x > midX) { edits.Add((' ', a[pre + x - 1])); x--; y--; }
            edits.Add(down ? ('+', b[pre + prevY]) : ('-', a[pre + prevX]));
            x = prevX;
            y = prevY;
        }
        while (x > 0) { edits.Add((' ', a[pre + x - 1])); x--; }
        edits.Reverse();
        return edits;
    }

    /// <summary>Within each changed run, removed lines before added ones, as a unified diff reads.</summary>
    private static List<(char, string)> DeletionsFirst(List<(char, string)> all)
    {
        var result = new List<(char, string)>(all.Count);
        for (var i = 0; i < all.Count;)
        {
            if (all[i].Item1 == ' ') { result.Add(all[i++]); continue; }
            var end = i;
            while (end < all.Count && all[end].Item1 != ' ') end++;
            for (var j = i; j < end; j++) if (all[j].Item1 == '-') result.Add(all[j]);
            for (var j = i; j < end; j++) if (all[j].Item1 == '+') result.Add(all[j]);
            i = end;
        }
        return result;
    }
}
