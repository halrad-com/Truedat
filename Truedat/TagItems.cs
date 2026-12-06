using System.Collections.Generic;

namespace Truedat
{
    /// <summary>The inventory of a file's tags: one row per item on disk, in the order found, with where it sits, what kind of
    /// thing it is, the text encoding it declares and its size. No values: a row says an item is there, not what it says.</summary>
    internal static class TagItems
    {
        internal sealed class Row
        {
            public string Block = "", Id = "", Detail = "", Kind = "";
            public string? Encoding;
            public long Bytes;
            /// <summary>A text item declared single-byte (Latin-1, or ID3v1 which declares nothing) that holds characters above 0x7F.</summary>
            public bool NonAscii;
            public string? Mime, PictureType, Sha256;
            public int Width, Height;
        }

        internal static List<Row> FromItems(IEnumerable<FileInspect.Item> items)
        {
            var rows = new List<Row>();
            foreach (var it in items)
                rows.Add(new Row
                {
                    Block = it.Block, Id = it.Id, Detail = it.Detail ?? "", Kind = it.Kind, Encoding = it.Encoding, Bytes = it.Bytes, NonAscii = it.NonAscii,
                    Mime = it.Mime, PictureType = it.PictureType, Sha256 = it.Sha256, Width = it.Width, Height = it.Height,
                });
            return rows;
        }
    }
}
