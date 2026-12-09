// Licensed under the MIT License. See LICENSE in the repository root.

using Microsoft.Extensions.DependencyInjection;

namespace WireCopy.Infrastructure.Mail;

/// <summary>workspace-ja1oc — registers what reads and keeps mail.</summary>
public static class MailDependencyInjection
{
    /// <summary>
    /// Adds the kept-mail store and the collector. Registering starts nothing: only the
    /// interactive session starts the collector, so a routine run in another process never
    /// reads the mailbox a second time.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddMail(this IServiceCollection services)
    {
        services.AddSingleton<MailStore>();
        services.AddSingleton<MailCollector>();
        return services;
    }
}
