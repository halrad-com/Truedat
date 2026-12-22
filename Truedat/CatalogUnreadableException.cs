using System;
using System.IO;

namespace Truedat
{
    /// <summary>A catalog is there and could not be read whole: held by another program, denied, or a set of numbered parts with
    /// one damaged or missing. Whoever loads a catalog in order to save it again must stop here, because saving what was read
    /// would drop the rest.</summary>
    internal sealed class CatalogUnreadableException : IOException
    {
        internal string Catalog { get; }

        internal CatalogUnreadableException(string catalog, string why, Exception? inner = null)
            : base($"The catalog {catalog} could not be read ({why.TrimEnd('.')}).", inner) { Catalog = catalog; }
    }
}
