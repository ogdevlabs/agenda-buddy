namespace AgendaBuddy.Customer.Core.Commands;

// Constructor takes only DI-resolvable services -- the per-request email comes from the command,
// not a per-instance constructor parameter.
public class UpdateCustomerCommandHandler(
    IMediator mediator,
    ICustomerService customerService,
    IEventStore eventStore)
    : IRequestHandler<UpdateCustomerCommand, Result<CustomerEntity>>
{
    public async Task<Result<CustomerEntity>> Handle(UpdateCustomerCommand request, CancellationToken cancellationToken)
    {
        GuardClause.ArgumentIsNotNull(request, nameof(request));

        await mediator.Publish(new UpdateCustomerEvent { CustomerEntity = request.CustomerEntity }, cancellationToken);

        var customer = await customerService.FindCustomerAsync(SupportTools<CustomerEntity>.FilterByEmail(request.Email));
        if (customer is null)
        {
            // Type string below is a pre-existing copy-paste defect ("UpdateProviderCommand" instead of
            // "UpdateCustomerCommand") that CustomerAuditTest's own remarks record as deliberately out of
            // scope to fix. Not corrected here either.
            await eventStore.SaveAsync(new Event
            {
                Id = ObjectId.GenerateNewId(),
                TimeStamp = DateTime.UtcNow,
                Status = "Failed",
                Type = "UpdateProviderCommand",
                Data = JsonSerializer.Serialize(request.CustomerEntity)
            });
            return Result.Fail<CustomerEntity>($"No customer found with email {request.Email}");
        }

        // Only the profile fields are taken from the body; everything else is the stored record's. The email is
        // the identity every route authorises against, and subscriptions, appointments, avatar, consent and
        // payment details each have their own write path.
        customer.FirstName = request.CustomerEntity.FirstName;
        customer.LastName = request.CustomerEntity.LastName;
        customer.PhoneNumber = request.CustomerEntity.PhoneNumber;

        var updateResult = await customerService.UpdateCustomerAsync(customer.Id.ToString(), customer);
        if (!updateResult)
        {
            // Pre-existing gap, preserved: no audit write on this branch, unlike the "record not found"
            // branch above -- same shape of gap Provider's own migration documented for its sibling
            // handler.
            return Result.Fail<CustomerEntity>($"Failed to update customer with email {request.Email}");
        }

        await eventStore.SaveAsync(new Event
        {
            Id = ObjectId.GenerateNewId(),
            TimeStamp = DateTime.UtcNow,
            Status = "Success",
            Type = nameof(UpdateCustomerCommand),
            Data = JsonSerializer.Serialize(customer)
        });
        return Result.Ok(customer);
    }
}
