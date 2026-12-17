namespace HuiYi;

/// What an AI call is for. Each role can use its own service and model, so a fast cheap model can
/// coach during the meeting while a stronger one writes the final notes. A role left unset uses the
/// service in use (`ActiveProvider`), which is how every call worked before roles existed.
public enum AiRole
{
    /// Tips during the meeting (会中助理): called every minute or so, wants the fastest model.
    Coach,
    /// Notes rewritten every ~45 s while the meeting runs.
    LiveNotes,
    /// The notes written when the meeting ends, the clean copy, Q&A and slides.
    Final,
}

/// One role's choice: a set-up service, optionally with another of its models, and a backup used
/// when the first fails (home host unreachable, rate limited…). Ids refer to `AppSettings.Providers`,
/// so keys stay in `AIKey` under the service's id.
public sealed class AiRoleChoice
{
    public string? ProviderId { get; set; }
    /// Another model of the same service; empty keeps the service's own model.
    public string? Model { get; set; }
    public string? FallbackProviderId { get; set; }
    public string? FallbackModel { get; set; }

    public bool IsEmpty => string.IsNullOrWhiteSpace(ProviderId) && string.IsNullOrWhiteSpace(Model)
        && string.IsNullOrWhiteSpace(FallbackProviderId) && string.IsNullOrWhiteSpace(FallbackModel);
}

public static class AiRoles
{
    public static readonly AiRole[] All = [AiRole.Coach, AiRole.LiveNotes, AiRole.Final];

    /// The key under `AppSettings.AiRoles`: stable text, so settings.json reads well and survives
    /// reordering the enum.
    public static string Key(AiRole role) => role switch
    {
        AiRole.Coach => "coach",
        AiRole.LiveNotes => "liveNotes",
        _ => "final",
    };

    /// The service a role calls: its own choice, else the service in use. `fallback` gives the
    /// backup instead, or null when none is set (or it is the same service and model as the main one).
    public static AiProvider? Resolve(AppSettings settings, AiRole role, bool fallback = false)
    {
        settings.AiRoles.TryGetValue(Key(role), out var choice);
        if (fallback)
        {
            if (choice == null || string.IsNullOrWhiteSpace(choice.FallbackProviderId)) return null;
            var backup = With(Find(settings, choice.FallbackProviderId), choice.FallbackModel);
            var main = Resolve(settings, role);
            return backup != null && main != null && backup.Id == main.Id && backup.Model == main.Model ? null : backup;
        }
        var provider = Find(settings, choice?.ProviderId) ?? settings.ActiveProvider();
        return With(provider, choice?.Model);
    }

    private static AiProvider? Find(AppSettings settings, string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : settings.Providers.FirstOrDefault(p => p.Id == id);

    /// The same service (same id, so the same key) asking another of its models.
    private static AiProvider? With(AiProvider? p, string? model) =>
        p == null || string.IsNullOrWhiteSpace(model) || model.Trim() == p.Model ? p
            : new AiProvider { Id = p.Id, Preset = p.Preset, Name = p.Name, BaseUrl = p.BaseUrl, Model = model.Trim() };

    /// Drops choices that name a service no longer set up (deleted in settings), so a role never
    /// points at nothing. Returns true when something changed.
    public static bool Prune(AppSettings settings)
    {
        var changed = false;
        foreach (var (key, choice) in settings.AiRoles.ToList())
        {
            if (choice.ProviderId is { } id && Find(settings, id) == null) { choice.ProviderId = null; choice.Model = null; changed = true; }
            if (choice.FallbackProviderId is { } f && Find(settings, f) == null) { choice.FallbackProviderId = null; choice.FallbackModel = null; changed = true; }
            if (choice.IsEmpty) { settings.AiRoles.Remove(key); changed = true; }
        }
        return changed;
    }
}
