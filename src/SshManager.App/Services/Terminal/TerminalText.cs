using System.Text;

namespace SshManager.App.Services.Terminal;

/// <summary>
/// 终端文本选择的纯逻辑（与 UI 无关，便于单测）：
/// 行文本构建（跳过双宽字符续格并记录列号映射）、双击选词边界、选区文本提取。
/// </summary>
public static class TerminalText
{
    /// <summary>
    /// 构建一条显示行的文本与“字符下标 → 终端列号”映射。
    /// 双宽字符的续格（Continuation）不产生字符，但列号照常推进，
    /// 因此文本下标与列号不再一一相等，搜索/选词需要经 Cols 映射回列。
    /// </summary>
    public static (string Text, int[] Cols) BuildLine(Cell[] line, int maxCols)
    {
        var sb = new StringBuilder(Math.Min(line.Length, maxCols));
        var cols = new List<int>(sb.Capacity);
        var n = Math.Min(line.Length, maxCols);
        for (var c = 0; c < n; c++)
        {
            if (line[c].Continuation) continue;
            sb.Append(line[c].Ch);
            cols.Add(c);
        }
        return (sb.ToString(), cols.ToArray());
    }

    /// <summary>字符分类（双击选词用）：空白 = 0；字母/数字/下划线 = 1；其他符号 = 2。</summary>
    public static int CharClass(char ch) =>
        char.IsWhiteSpace(ch) ? 0 : char.IsLetterOrDigit(ch) || ch == '_' ? 1 : 2;

    /// <summary>
    /// 双击选词：从行内 col 出发向两侧扩展到同类字符边界。
    /// 返回列号区间 [start, end)（end 为排他列——正好覆盖双宽字符的续格）。
    /// </summary>
    public static (int Start, int End) WordRange(Cell[] line, int maxCols, int col)
    {
        var n = Math.Min(line.Length, maxCols);
        if (n == 0) return (0, 0);
        col = Math.Clamp(col, 0, n - 1);
        // 点在续格上 → 退到双宽字符起点
        if (line[col].Continuation && col > 0) col--;

        var cls = CharClass(line[col].Ch);
        var start = col;
        while (start > 0 && CharClass(line[start - 1].Ch) == cls && !line[start].Continuation)
            start--;
        var end = col + 1;
        // end 推进：越过同类字符及其续格
        while (end < n)
        {
            if (line[end].Continuation) { end++; continue; }
            if (CharClass(line[end].Ch) != cls) break;
            end++;
        }
        return (start, end);
    }

    /// <summary>提取行内 [fromCol, toCol) 的文本（跳过续格、去行尾空白）。</summary>
    public static string Extract(Cell[] line, int fromCol, int toCol)
    {
        var n = Math.Min(line.Length, toCol);
        var sb = new StringBuilder(Math.Max(0, n - fromCol));
        for (var c = Math.Max(0, fromCol); c < n; c++)
        {
            if (line[c].Continuation) continue;
            sb.Append(line[c].Ch);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 提取一个选区的完整文本（多行）。
    /// box=false：常规选择——首行从 startCol 起、末行止于 endCol（排他）、中间行整行；
    /// box=true：块选择——每行都取 [startCol, endCol)。
    /// 行尾空白剔除、行间以 \n 连接（与 Windows Terminal 一致）。
    /// </summary>
    public static string ExtractRange(TerminalBuffer buf, int startLine, int startCol,
        int endLine, int endCol, bool box)
    {
        if (buf == null || endLine < startLine) return "";
        var sb = new StringBuilder();
        for (var l = startLine; l <= endLine; l++)
        {
            var line = buf.GetAbsLine(l);
            if (line == null) { sb.Append('\n'); continue; }
            int from = box ? startCol : l == startLine ? startCol : 0;
            int to = box ? endCol : l == endLine ? endCol : buf.Cols;
            var piece = Extract(line, from, Math.Max(from, to));
            if (l > startLine) sb.Append('\n');
            sb.Append(piece);
        }
        return sb.ToString();
    }
}
