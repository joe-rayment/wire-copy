// Licensed under the MIT License. See LICENSE in the repository root.

using Microsoft.Extensions.DependencyInjection;

namespace WireCopy.Infrastructure.Mail;

/// <summary>workspace-ja1oc — registers what reads and keeps mail.</summary>
public static class MailDependencyInjection
{
    /// <summary>
    /// Adds the kept-mail store, the collector and what sends kept mail to audio. Registering
    /// starts nothing: only the interactive session starts them, so a routine run in another
    /// process never reads the mailbox, or narrates a mail, a second time.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddMail(this IServiceCollection services)
    {
        services.AddSingleton<MailStore>();
        services.AddSingleton<MailCollector>();

        // The audio line asks this before it loads any page: a kept mail is narrated from what is kept.
        services.AddSingleton<MailArticles>();
        services.AddSingleton<Podcast.IStoredArticleSource>(sp => sp.GetRequiredService<MailArticles>());
        services.AddSingleton<MailAudio>();
        return services;
    }
}
