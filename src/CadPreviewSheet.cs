using System;
using System.Collections.Generic;
using System.Globalization;

namespace TrackpadForceClick
{
    internal sealed class CadPreviewSheet
    {
        internal readonly string Name, BlockHandle;
        internal readonly int Order;
        internal readonly double WidthMm, HeightMm;

        internal CadPreviewSheet(string name, int order, string blockHandle, double widthMm, double heightMm)
        {
            Name = name;
            Order = order;
            BlockHandle = blockHandle;
            WidthMm = widthMm;
            HeightMm = heightMm;
        }

        internal string Footer(int pages)
        {
            return Format(pages, WidthMm, HeightMm);
        }

        internal static string Format(int pages, double widthMm = 0, double heightMm = 0)
        {
            var parts = new List<string>(2);
            if (pages > 0) parts.Add(pages.ToString(CultureInfo.CurrentCulture) + " 页");
            if (widthMm > 0 && heightMm > 0 && widthMm <= 1000000 && heightMm <= 1000000)
            {
                parts.Add(string.Format(CultureInfo.CurrentCulture, "{0:0.##} × {1:0.##} mm", widthMm, heightMm));
            }
            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }
    }
}
