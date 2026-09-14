using System.Text;

namespace RipperStudio.Core.Ripping;

/// <summary>Emits overlapping references as one byte interval with labels at their original offsets.</summary>
internal static class DataLayout
{
    private sealed record Item(DataReference Reference, string Label, DataRefKind Kind, byte[] Bytes)
    {
        public ulong Start => Reference.Va;
        public ulong End => checked(Start + (ulong)Bytes.Length);
    }

    public static void Write(StringBuilder sb, RipResult rip,
        IReadOnlyDictionary<ulong, string> labels, IReadOnlyDictionary<ulong, DataRefKind> kinds)
    {
        var items = rip.DataReferences.OrderBy(d => d.Va)
            .Select(d => new Item(d, labels[d.Va], kinds[d.Va], d.ExportBytes(kinds[d.Va]))).ToList();
        for (int i = 0; i < items.Count;)
        {
            int endIndex = i + 1;
            ulong end = items[i].End;
            while (endIndex < items.Count && items[endIndex].Start < end)
            {
                end = Math.Max(end, items[endIndex].End);
                endIndex++;
            }
            // Comments get their own line so long string declarations remain within MASM limits.
            for (int j = i; j < endIndex; j++)
            {
                var refs = items[j].Reference.ReferencedFrom;
                sb.AppendLine($"; {items[j].Label}: ref'd from {string.Join(", ", refs.Take(8).Select(v => $"0x{v:X}"))}" +
                    (refs.Count > 8 ? $", +{refs.Count - 8} more" : ""));
            }
            if (endIndex == i + 1)
            {
                sb.AppendLine(items[i].Reference.ToAsm(items[i].Label, items[i].Kind));
            }
            else
            {
                ulong start = items[i].Start;
                var bytes = new byte[checked((int)(end - start))];
                foreach (var item in items.GetRange(i, endIndex - i))
                    item.Bytes.CopyTo(bytes, checked((int)(item.Start - start)));
                for (int j = i; j < endIndex; j++)
                {
                    sb.AppendLine($"{items[j].Label} label byte");
                    int offset = checked((int)(items[j].Start - start));
                    int stop = j + 1 < endIndex ? checked((int)(items[j + 1].Start - start)) : bytes.Length;
                    for (; offset < stop; offset += 16)
                    {
                        int count = Math.Min(16, stop - offset);
                        sb.AppendLine("    db " + string.Join(",", bytes.AsSpan(offset, count).ToArray().Select(b => $"0{b:X2}h")));
                    }
                }
            }
            i = endIndex;
        }
    }
}
