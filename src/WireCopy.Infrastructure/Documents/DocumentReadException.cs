// <copyright file="DocumentReadException.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

using WireCopy.Application.DTOs.Documents;

namespace WireCopy.Infrastructure.Documents;

/// <summary>A format reader's way of saying why it could not read a file. Carries no text from the file.</summary>
public sealed class DocumentReadException : Exception
{
    public DocumentReadException(DocumentParseFailure failure)
        : base(failure.ToString())
    {
        Failure = failure;
    }

    public DocumentParseFailure Failure { get; }
}
