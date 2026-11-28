// <copyright file="PrivateDocumentException.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

namespace WireCopy.Infrastructure.Documents;

/// <summary>
/// A store or a sender was handed a private document and refused it (workspace-80vp3).
/// The message is the fixed line shown to the user; it never carries anything of the
/// document, so it is safe wherever an exception message ends up.
/// </summary>
public sealed class PrivateDocumentException : InvalidOperationException
{
    public PrivateDocumentException()
        : base(PrivateDocuments.NotSaved)
    {
    }

    public PrivateDocumentException(string message)
        : base(message)
    {
    }

    public PrivateDocumentException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
