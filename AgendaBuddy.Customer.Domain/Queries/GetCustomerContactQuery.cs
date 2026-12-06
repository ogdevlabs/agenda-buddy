using AgendaBuddy.Customer.Domain.Responses;

namespace AgendaBuddy.Customer.Domain.Queries;

/// <summary>
/// One customer as a contact of <see cref="ProviderEmail"/>. Fails, indistinguishably from a missing customer,
/// when the two are not related.
/// </summary>
[ExcludeFromCodeCoverage]
public class GetCustomerContactQuery : IRequest<Result<CustomerContact>>
{
    public required CustomerEntity Customer { get; set; }

    public required string ProviderEmail { get; set; }
}
