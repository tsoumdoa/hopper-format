using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;

namespace HopperFormat
{
    internal static class PanelFit
    {
        private const int MaxWidth = 400, MaxHeight = 300, ScrollBarWidth = 8;
        // Far more than fits at the maximum size. GDI+ fails on much longer strings.
        private const int MaxMeasuredLength = 10000;

        // Read after PerformLayout so Grasshopper supplies the exact index column
        // (including the digit count of the longest branch).
        internal static Size? Measure(GH_Panel panel)
        {
            bool user = panel.SourceCount == 0;
            if (user ? string.IsNullOrEmpty(panel.UserText) : panel.VolatileData.IsEmpty) return null;
            var attributes = (GH_PanelAttributes)panel.Attributes;
            var font = panel.Properties.Font;
            bool fill = user && panel.Properties.Multiline;
            var title = string.IsNullOrEmpty(panel.NickName) ? Size.Empty
                : GH_FontServer.MeasureString(Bounded(panel.NickName), GH_FontServer.StandardAdjusted);
            int titleHeight = title.IsEmpty ? 0 : title.Height + 3;
            // Grasshopper never draws a panel shorter than its title plus 20.
            if (titleHeight + 20 > MaxHeight) return null;
            int width = Math.Max(50, title.Width + 6);
            int height = titleHeight + Math.Clamp(attributes.MarginTop, 0, MaxHeight) + 6;

            // GH_PanelAttributes passes ContentBounds to GH_StringList, then each
            // item subtracts the margins again from that already inset width.
            // Each side is limited to 49% of the panel width. A smaller panel
            // already reserves at least twice the requested margin below.
            const int maxSide = (int)(MaxWidth * .49);
            int left = Math.Clamp(attributes.MarginLeft, 0, maxSide);
            int right = Math.Clamp(attributes.MarginRight, 0, maxSide);
            int inset = 2 * (left + right) + ScrollBarWidth;
            int index = attributes.IndexBounds.Width;
            var rows = new List<(string Text, bool Path, int Height)>();
            int minimum = height;
            foreach (var (content, path) in Items(panel, fill))
            {
                var text = Bounded(content);
                var size = GH_FontServer.MeasureString(text, font);
                // Match auto-resize's 20 extra units (8 for the scrollbar).
                width = Math.Max(width, size.Width + inset + (path ? 2 : index) + 12);
                int h = path ? GH_FontServer.MeasureString("M", font, 1000).Height + 6 : size.Height;
                rows.Add((text, path, h));
                // The display stack gives every row at least 16 units. Even
                // unwrapped, no later item can be visible past this point.
                minimum += Math.Max(16, h);
                if (minimum >= MaxHeight) break;
            }
            if (rows.Count == 0) return null;
            width = Math.Min(width, MaxWidth);
            if (minimum >= MaxHeight) return new Size(width, MaxHeight);
            int available = Math.Max(1, width - inset - index);
            foreach (var row in rows)
            {
                int h = !row.Path && (fill || panel.Properties.Wrap)
                    ? GH_FontServer.MeasureString(row.Text, font, available).Height : row.Height;
                height += Math.Max(16, h);
                if (height >= MaxHeight) break;
            }
            return new Size(width, Math.Clamp(height, titleHeight + 20, MaxHeight));
        }

        private static IEnumerable<(string Text, bool Path)> Items(GH_Panel panel, bool fill)
        {
            if (fill)
            {
                yield return (panel.UserText, false);
                yield break;
            }
            // Before the first solution a source-free list may only have user text.
            if (panel.VolatileData.IsEmpty)
            {
                if (panel.Properties.DrawPaths) yield return ("{0}", true);
                using var lines = new StringReader(panel.UserText);
                while (lines.ReadLine() is string line) yield return (Entry(line), false);
                if (panel.UserText[^1] is '\r' or '\n') yield return (Entry(""), false);
                yield break;
            }
            var data = (GH_Structure<GH_String>)panel.VolatileData;
            for (int i = 0; i < data.PathCount; i++)
            {
                if (panel.Properties.DrawPaths) yield return (data.Paths[i].ToString(), true);
                var branch = data.Branches[i];
                if (branch != null)
                    foreach (var item in branch) yield return (Entry(item?.Value), false);
            }
        }

        private static string Bounded(string text) => text.Length > MaxMeasuredLength ? text.Substring(0, MaxMeasuredLength) : text;
        private static string Entry(string value) => value == null ? "<null>" : value.Length == 0 ? "<empty>" : value;
    }
}
