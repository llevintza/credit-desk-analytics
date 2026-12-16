namespace Levisoft.ProductName.Features.ContextName.SliceName;

/// <summary>Read request. Identifiers a client may choose (columns, sort keys) are resolved through the column catalog.</summary>
public sealed record SliceNameQuery(int Offset = 0, int Take = 100);
