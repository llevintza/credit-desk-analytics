using Levisoft.ProductName.SharedKernel;

namespace Levisoft.ProductName.Features.ContextName.SliceName;

internal static class SliceNameValidator
{
#if (isQuery)
    public static Error? Validate(SliceNameQuery query)
    {
        if (query.Take is < 1 or > 500) return Error.Validation("take", "Take must be between 1 and 500.");
        if (query.Offset < 0) return Error.Validation("offset", "Offset must not be negative.");
        return null;
    }
#else
    public static Error? Validate(SliceNameCommand command)
    {
        if (command.PortfolioId <= 0) return Error.Validation("portfolioId", "PortfolioId must be positive.");
        return null;
    }
#endif
}
