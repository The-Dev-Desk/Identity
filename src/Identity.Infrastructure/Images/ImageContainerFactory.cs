using Azure.Core;
using Azure.Identity;
using Azure.Storage.Blobs;
using Identity.Infrastructure.Security;

namespace Identity.Infrastructure.Images;

/// <summary>Creates a private image container client using Azurite or Azure managed identity.</summary>
internal static class ImageContainerFactory
{
    /// <summary>Creates the image container client without creating or changing the container.</summary>
    /// <param name="isDevelopment">Whether the application is running in Development.</param>
    /// <param name="useAzurite">Whether to connect to the local Azurite development storage account.</param>
    /// <param name="serviceUri">The Azure Blob service origin, or null when using Azurite.</param>
    /// <param name="managedIdentityClientId">The optional user-assigned managed identity client identifier.</param>
    /// <param name="containerName">The existing Blob container name.</param>
    /// <param name="useAzureCliCredential">Whether to use Azure CLI authentication for an explicit operator command.</param>
    /// <returns>The configured private container client.</returns>
    internal static BlobContainerClient Create(bool isDevelopment, bool useAzurite, Uri? serviceUri,
        string? managedIdentityClientId, string containerName = "images", bool useAzureCliCredential = false)
    {
        if (string.IsNullOrWhiteSpace(containerName) || containerName.Length is < 3 or > 63 ||
            containerName[0] == '-' || containerName[^1] == '-' ||
            containerName.Contains("--", StringComparison.Ordinal) ||
            containerName.Any(character => character is not (>= 'a' and <= 'z') and not (>= '0' and <= '9') and not '-'))
            throw new ArgumentException("The Blob container name must use lowercase letters, digits, or hyphens.", nameof(containerName));
        if (useAzureCliCredential && (!isDevelopment || useAzurite || managedIdentityClientId is not null))
            throw new InvalidOperationException("Azure CLI credentials are restricted to explicit Development operator commands.");
        var options = new BlobClientOptions
        {
            Retry =
            {
                Mode = RetryMode.Exponential,
                MaxRetries = 3,
                NetworkTimeout = TimeSpan.FromSeconds(10)
            }
        };
        if (useAzurite)
        {
            if (!isDevelopment || serviceUri is not null || managedIdentityClientId is not null)
                throw new InvalidOperationException("Azurite requires Development and cannot be combined with Azure storage settings.");
            return new BlobContainerClient("UseDevelopmentStorage=true", containerName, options);
        }

        if (serviceUri is null || !serviceUri.IsAbsoluteUri || serviceUri.Scheme != Uri.UriSchemeHttps ||
            !serviceUri.IsDefaultPort || serviceUri.AbsolutePath != "/" || !string.IsNullOrEmpty(serviceUri.UserInfo) ||
            !string.IsNullOrEmpty(serviceUri.Query) || !string.IsNullOrEmpty(serviceUri.Fragment))
            throw new ArgumentException("The Azure Blob service URI must be an HTTPS origin.", nameof(serviceUri));
        const string suffix = ".blob.core.windows.net";
        var host = serviceUri.IdnHost;
        if (!host.EndsWith(suffix, StringComparison.Ordinal) ||
            host[..^suffix.Length] is not { Length: >= 3 and <= 24 } account ||
            account.Any(character => character is not (>= 'a' and <= 'z') and not (>= '0' and <= '9')))
            throw new ArgumentException("The Azure Blob service URI must identify a storage account.", nameof(serviceUri));

        TokenCredential credential = useAzureCliCredential
            ? new AzureCliCredential()
            : new ManagedIdentityCredential(new ManagedIdentityCredentialOptions(
                KeyVaultInvitationEncryptionKeyProvider.ResolveManagedIdentity(managedIdentityClientId)));
        return new BlobContainerClient(new Uri(serviceUri, containerName), credential, options);
    }
}
