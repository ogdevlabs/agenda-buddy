using AgendaBuddy.Customer.Domain.Responses;

namespace AgendaBuddy.Customer.Domain.Queries;

/// <summary>The customers related to <see cref="ProviderEmail"/>, as contacts — never the whole table.</summary>
[ExcludeFromCodeCoverage]
public class GetCustomersQuery : IRequest<Result<PagedResponse<CustomerContact>>>
{
    public required PageRequest Page { get; set; }

    public required string ProviderEmail { get; set; }
}
