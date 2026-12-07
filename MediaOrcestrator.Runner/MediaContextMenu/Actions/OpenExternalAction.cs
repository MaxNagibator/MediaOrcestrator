using MediaOrcestrator.Modules;
using System.Diagnostics;

namespace MediaOrcestrator.Runner.MediaContextMenu.Actions;

internal sealed class OpenExternalAction : IMediaMenuAction
{
    private const int ConfirmThreshold = 5;

    public int Order => 650;

    public IEnumerable<MenuItemSpec> Build(MediaSelection selection, MediaActionContext ctx)
    {
        var sources = selection.SpecificSource != null
            ? [selection.SpecificSource]
            : ctx.Orcestrator.GetSources();

        foreach (var source in sources)
        {
            if (source.Type == null)
            {
                continue;
            }

            var uris = new List<Uri>();
            var unresolvedIds = new List<string>();

            foreach (var media in selection.Items)
            {
                var link = media.Sources.FirstOrDefault(s => s.SourceId == source.Id
                                                             && s.Status != MediaStatus.Skipped
                                                             && !string.IsNullOrEmpty(s.ExternalId));

                if (link == null)
                {
                    continue;
                }

                var metadata = media.Metadata.ForSource(source.Id);
                var uri = source.Type.GetExternalUri(link.ExternalId, source.Settings, metadata);

                if (uri != null)
                {
                    uris.Add(uri);
                }
                else if (source.Type is IExternalUriResolver)
                {
                    unresolvedIds.Add(link.ExternalId);
                }
            }

            var count = uris.Count + unresolvedIds.Count;
            if (count == 0)
            {
                continue;
            }

            var text = source.TypeId == "Instagram"
                ? selection.IsBatch ? $"Открыть в Instagram ({count})" : "Открыть в Instagram"
                : selection.IsBatch ? $"Открыть в {source.TitleFull} ({count})" : $"Открыть: {source.TitleFull}";


            yield return new(text, MenuIcons.Open)
            {
                Execute = () => OpenAll(uris, unresolvedIds, source, ctx),
            };
        }
    }

    private static async Task OpenAll(IReadOnlyList<Uri> uris, IReadOnlyList<string> unresolvedIds,
        Domain.Source source, MediaActionContext ctx)
    {
        var count = uris.Count + unresolvedIds.Count;
        if (count > ConfirmThreshold)
        {
            var confirm = MessageBox.Show(ctx.Ui.Owner,
                $"Открыть {count} внешних ссылок в браузере?",
                "Подтверждение",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (confirm != DialogResult.Yes)
            {
                return;
            }
        }

        foreach (var uri in uris)
        {
            Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
        }

        if (source.Type is IExternalUriResolver resolver)
        {
            var errors = new List<string>();
            foreach (var id in unresolvedIds)
            {
                try
                {
                    var uri = await resolver.ResolveExternalUriAsync(id, source.Settings);
                    Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    errors.Add(ex.Message);
                }
            }

            if (errors.Count > 0)
                MessageBox.Show(ctx.Ui.Owner, string.Join(Environment.NewLine, errors), "Не удалось открыть публикацию",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
