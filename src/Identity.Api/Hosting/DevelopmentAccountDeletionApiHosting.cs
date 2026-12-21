using Identity.Application.Features.Users.Deletion;
using Identity.Infrastructure.Persistence.Operations;
using Identity.Infrastructure.Persistence.Users.Deletion;

namespace Identity.Api.Hosting;

/// <summary>Registers the guarded development account-deletion services.</summary>
internal static class DevelopmentAccountDeletionApiHosting
{
    /// <summary>Configures account deletion when the development guard is enrolled.</summary>
    /// <param name="builder">The application builder.</param>
    /// <param name="enrollment">The current deletion enrollment.</param>
    /// <param name="runtime">The verified deletion runtime, if available.</param>
    /// <param name="iamEnabled">Whether identity management is enabled.</param>
    /// <returns>Whether account deletion was configured.</returns>
    internal static bool Configure(WebApplicationBuilder builder, DevelopmentDeletionEnrollment enrollment,
        DevelopmentDeletionRuntime? runtime, bool iamEnabled)
    {
        if (!builder.Configuration.GetValue<bool>("Iam:AccountDeletionEnabled"))
            return false;
        if (!iamEnabled || !builder.Environment.IsDevelopment() || !enrollment.IsEnrolled || runtime is null)
            throw new InvalidOperationException("Account deletion requires an enrolled Development IAM host.");
        var connections = new DevelopmentAccountDeletionConnections(
            builder.Configuration.GetConnectionString("IdentityAccountDeletion")!,
            builder.Configuration.GetConnectionString("IdentityAccountRecovery")!,
            builder.Configuration.GetConnectionString("IdentityOrganizationRecovery")!, enrollment.JournalPath, runtime.RecoveryGeneration);
        connections.VerifyMutationTargetAsync(runtime, CancellationToken.None).GetAwaiter().GetResult();
        var gate = new DevelopmentAccountDeletionGate(runtime, enrollment, builder.Configuration["Iam:Issuer"]!);
        builder.Services.AddSingleton<IDevelopmentAccountDeletionGate>(_ => gate);
        builder.Services.AddDevelopmentAccountDeletionQueue(builder.Environment, connections);
        return true;
    }
}
