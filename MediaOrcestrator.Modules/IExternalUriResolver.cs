namespace MediaOrcestrator.Modules;

public interface IExternalUriResolver
{
    Task<Uri> ResolveExternalUriAsync(string externalId, Dictionary<string, string> settings,
        CancellationToken cancellationToken = default);
}
