using System.Globalization;
using Dupli.Server.Domain.Monitoring;
using Dupli.Server.Domain.Operators;

namespace Dupli.Server.Auth;

/// <summary>Plain-text emails of Local mode (activation and password reset links), in English or Italian.</summary>
public static class LocalAuthMessages
{
    public static Notification Link(string? language, string purpose, string url, DateTimeOffset expiresAt)
    {
        var italian = string.Equals(language, "it", StringComparison.OrdinalIgnoreCase);
        var until = expiresAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        return (purpose == OperatorTokenPurpose.Activation, italian) switch
        {
            (true, false) => new Notification(
                "Activate your Dupli account",
                $"You have been invited to Dupli.\n\nOpen this link to choose your password:\n{url}\n\nThe link can be used once and expires on {until}.\n"),
            (true, true) => new Notification(
                "Attiva il tuo account Dupli",
                $"Sei stato invitato su Dupli.\n\nApri questo link per scegliere la password:\n{url}\n\nIl link e' monouso e scade il {until}.\n"),
            (false, false) => new Notification(
                "Reset your Dupli password",
                $"A password reset was requested for your Dupli account.\n\nOpen this link to choose a new password:\n{url}\n\nThe link can be used once and expires on {until}. If you did not ask for it, ignore this email: your password is unchanged.\n"),
            (false, true) => new Notification(
                "Reimposta la password di Dupli",
                $"E' stato richiesto il reset della password del tuo account Dupli.\n\nApri questo link per scegliere una nuova password:\n{url}\n\nIl link e' monouso e scade il {until}. Se non l'hai chiesto tu, ignora questa email: la password non cambia.\n"),
        };
    }
}
