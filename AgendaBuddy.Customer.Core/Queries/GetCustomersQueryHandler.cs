namespace AgendaBuddy.Customer.Core.Queries;

// Always returns Result.Ok, even for an empty page: an empty customer list is a valid 200, not a
// failure. The audit record still distinguishes empty from non-empty (Failure vs Success) -- an AUDIT
// distinction only, not a control-flow one.
//
// Scoped to the calling provider's own subscribers and appointment counterparties, and projected to
// CustomerContact. The Provider role is self-assignable at registration, so a role check alone handed every
// customer's phone number and payment details to anyone who registered as a provider.
public class GetCustomersQueryHandler(
    IMediator mediator,
    ICustomerService customerService,
    IProviderService providerService,
    IEventStore eventStore)
    : IRequestHandler<GetCustomersQuery, Result<PagedResponse<CustomerContact>>>
{
    public async Task<Result<PagedResponse<CustomerContact>>> Handle(GetCustomersQuery request, CancellationToken cancellationToken)
    {
        GuardClause.ArgumentIsNotNull(request, nameof(request));

        await mediator.Publish(new GetAllCustomersEvent(), cancellationToken);

        var counterparts = await CustomerRelationship.CounterpartEmailsAsync(providerService, request.ProviderEmail);
        var (items, totalCount) = await customerService.GetPagedRelatedCustomersAsync(
            request.ProviderEmail, counterparts, request.Page.Skip, request.Page.PageSize);
        var contacts = items.Select(customer => CustomerContact.From(customer, request.ProviderEmail)).ToList();

        await eventStore.SaveAsync(contacts.Count != 0
            ? QueryAudit.Success(nameof(GetCustomersQuery), contacts.Count)
            : QueryAudit.Failure(nameof(GetCustomersQuery)));

        return Result.Ok(PagedResponse<CustomerContact>.From(contacts, totalCount, request.Page));
    }
}
