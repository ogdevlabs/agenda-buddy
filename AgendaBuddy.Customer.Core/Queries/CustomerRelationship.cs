namespace AgendaBuddy.Customer.Core.Queries;

/// <summary>
/// Whether a provider may see a customer at all: the customer subscribes to them, or they share an appointment.
/// </summary>
/// <remarks>
/// The subscription is the customer's own list, which only the customer can write. The appointment side is read
/// off the provider's embedded copy, which the profile PUT does not let the provider rewrite.
/// </remarks>
public static class CustomerRelationship
{
    public static async Task<List<string>> CounterpartEmailsAsync(IProviderService providerService, string providerEmail)
    {
        var provider = await providerService.FindProvidersAsync(SupportTools<ProviderEntity>.FilterByEmail(providerEmail));

        return provider?.AppointmentEntities?
            .Select(appointment => appointment.EmailCustomer)
            .Where(email => !string.IsNullOrWhiteSpace(email))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];
    }

    public static async Task<bool> IsRelatedAsync(
        IProviderService providerService, CustomerEntity customer, string providerEmail)
    {
        if (CustomerContact.SubscribesTo(customer, providerEmail))
            return true;

        var counterparts = await CounterpartEmailsAsync(providerService, providerEmail);
        return counterparts.Contains(customer.Email ?? string.Empty, StringComparer.OrdinalIgnoreCase);
    }
}
