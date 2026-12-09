namespace Levisoft.ProductName.Features.ContextName.SliceName;

/// <summary>
/// Write request. Money is decimal end to end. It carries no PortfolioId: which portfolio an aggregate belongs to is
/// read from the database inside the caller's PortfolioScope (ADR-0021, ADR-0036 §2), never taken from the client.
/// </summary>
public sealed record SliceNameCommand(long Id, decimal Amount);
