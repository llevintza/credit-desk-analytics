namespace Levisoft.ProductName.Features.ContextName.SliceName;

/// <summary>Write request. Money is decimal end to end.</summary>
public sealed record SliceNameCommand(long Id, int PortfolioId, decimal Amount);
