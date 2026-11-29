// <copyright file="BrowserOrchestrator.Phone.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

namespace WireCopy.Infrastructure.Browser;

/// <summary>
/// Collecting from a phone (workspace-20vcl): g p shows the code the phone is pointed at
/// and takes the sealed pages it hands over into the Reading List.
/// </summary>
public partial class BrowserOrchestrator
{
    private Task OpenPhoneTillAsync(CancellationToken cancellationToken) =>
        CommandHandlers.PhoneTillScreen.OpenAsync(_commandContext, cancellationToken);
}
