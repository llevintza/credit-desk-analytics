namespace Levisoft.ProductName.Features.ContextName.SliceName;

/// <summary>The DTO this slice returns. Never an aggregate or an EF entity. Weighted values are null, never NaN.</summary>
public sealed record SliceNameResponse(long Id, decimal Amount);
