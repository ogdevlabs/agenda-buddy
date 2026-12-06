namespace AgendaBuddy.Customer.Core.Queries;

public class GetCustomerContactQueryHandler(
    IProviderService providerService,
    IEventStore eventStore)
    : IRequestHandler<GetCustomerContactQuery, Result<CustomerContact>>
{
    public async Task<Result<CustomerContact>> Handle(GetCustomerContactQuery request, CancellationToken cancellationToken)
    {
        GuardClause.ArgumentIsNotNull(request, nameof(request));

        if (!await CustomerRelationship.IsRelatedAsync(providerService, request.Customer, request.ProviderEmail))
        {
            await eventStore.SaveAsync(QueryAudit.Failure(nameof(GetCustomerContactQuery)));
            return Result.Fail<CustomerContact>("No such customer.");
        }

        await eventStore.SaveAsync(QueryAudit.Success(nameof(GetCustomerContactQuery), 1));
        return Result.Ok(CustomerContact.From(request.Customer, request.ProviderEmail));
    }
}
