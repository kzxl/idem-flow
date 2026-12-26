using System;
using System.Collections.Generic;

namespace IdemFlow.AspNetCore
{
    /// <summary>
    /// HTTP-specific options for the IdemFlow middleware and endpoint filter.
    /// </summary>
    public sealed class IdemFlowHttpOptions
    {
        /// <summary>
        /// Gets or sets whether the middleware enforces idempotency for every POST/PUT/PATCH/DELETE request
        /// carrying the key header, even without <see cref="IdempotentAttribute"/>. Default: <c>false</c>.
        /// </summary>
        public bool EnableForAllUnsafeMethods { get; set; }

        /// <summary>
        /// Gets the response headers captured and replayed verbatim. Content-Type is always replayed separately.
        /// </summary>
        public ISet<string> ReplayableResponseHeaders { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Location",
            "ETag",
            "Last-Modified",
            "Cache-Control",
            "Content-Language",
            "Content-Disposition"
        };
    }
}
