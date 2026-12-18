// Copyright (c) Microsoft Corporation
// SPDX-License-Identifier: Apache-2.0

using Substrait.Core.Extension.Functions;
using Substrait.Core.Type;

namespace Substrait.Core.Extension.Types;

/// <summary>
/// A type variation declared by a plan but not found in the loaded extensions.
/// </summary>
/// <param name="namespaceStr">The extension URN declaring the variation.</param>
/// <param name="name">The variation name.</param>
internal sealed class UnresolvedTypeVariation(string namespaceStr, string name) : ITypeVariation, IEquatable<UnresolvedTypeVariation>
{
    /// <inheritdoc/>
    public string Namespace { get; } = namespaceStr;

    /// <inheritdoc/>
    public string Name { get; } = name;

    /// <inheritdoc/>
    public string Description => string.Empty;

    /// <summary>Gets an empty string, as the base type is unknown.</summary>
    public string BaseTypeName => string.Empty;

    /// <summary>Gets <see cref="FunctionBehavior.INHERITS"/>, the default function behavior.</summary>
    public FunctionBehavior FunctionBehavior => FunctionBehavior.INHERITS;

    /// <summary>Accepts any type, as the base type is unknown.</summary>
    /// <param name="type">The type to test.</param>
    /// <returns>Always true.</returns>
    public bool IsCompatible(IType type) => true;

    /// <inheritdoc/>
    public bool Equals(UnresolvedTypeVariation? other) =>
        other is not null && this.Namespace.Equals(other.Namespace) && this.Name.Equals(other.Name);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => this.Equals(obj as UnresolvedTypeVariation);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(this.Namespace, this.Name);
}
