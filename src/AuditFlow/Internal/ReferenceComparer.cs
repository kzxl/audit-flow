using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace AuditFlow.Internal
{
    /// <summary>Reference-identity equality comparer (netstandard2.0 lacks <c>ReferenceEqualityComparer</c>).</summary>
    internal sealed class ReferenceComparer : IEqualityComparer<object>
    {
        public static readonly ReferenceComparer Instance = new ReferenceComparer();

        private ReferenceComparer()
        {
        }

        public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);

        public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
