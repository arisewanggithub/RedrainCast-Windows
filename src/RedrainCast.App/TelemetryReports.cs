using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using RedrainCast.Protocol;
using RedrainCast.Send.Core;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace RedrainCast.App;

public sealed partial class MainWindow
{
    private async Task ShowTelemetryReportsAsync()
    {
        var worker = telemetryReports ?? throw new InvalidOperationException("Automatic report storage is unavailable in an isolated test.");
        var ids = await worker.ListAsync();
        var selection = new ComboBox
        {
            ItemsSource = ids.Select(id => new ComboBoxItem { Tag = id, Content = id.ToString("N") }).ToArray(),
            SelectedIndex = ids.Count > 0 ? 0 : -1,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FlowDirection = FlowDirection.LeftToRight
        };
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var privacy = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(privacy);
        content.Children.Add(selection);
        content.Children.Add(summary);
        var dialog = new ContentDialog { Content = new ScrollViewer { Content = content } };
        byte[]? selectedPayload = null;
        long? localFailure = null, incompleteReasons = null, omitted = null;
        bool? receiverComplete = null;
        long? missingPublications = null;
        int? senderReasons = null;
        bool? senderCleanup = null;
        bool? reportFinal = null;
        int? reportRevision = null;
        long? pressureObservations = null;
        void RefreshLabels()
        {
            dialog.Title = L("TelemetryReports");
            dialog.PrimaryButtonText = L("Save");
            dialog.SecondaryButtonText = L("TelemetryClear");
            dialog.CloseButtonText = L("Cancel");
            privacy.Text = L("TelemetryPrivacy");
            summary.Text = localFailure is null ? L("TelemetryEmpty") :
                L("TelemetrySummary", localFailure == 0 ? L("TelemetryNoLocalFailure") :
                    ((TelemetryLocalFailure)localFailure.Value).ToString(),
                    incompleteReasons!.Value.ToString(strings.Culture),
                    omitted!.Value.ToString(strings.Culture)) + "\n" +
                L("TechnicalDetails", strings.LeftToRight(
                    $"receiverComplete={receiverComplete?.ToString() ?? "UNKNOWN"}; " +
                    $"missingPublications={missingPublications?.ToString(CultureInfo.InvariantCulture) ?? "UNKNOWN"}; " +
                    $"senderIncompleteReasons={senderReasons?.ToString(CultureInfo.InvariantCulture) ?? "UNKNOWN"}; " +
                    $"senderCleanupSucceeded={senderCleanup?.ToString() ?? "UNKNOWN"}; " +
                    $"localPressureCount={pressureObservations?.ToString(CultureInfo.InvariantCulture) ?? "UNKNOWN"}; " +
                    $"reportFinal={reportFinal?.ToString() ?? "UNKNOWN"}; " +
                    $"reportRevision={reportRevision?.ToString(CultureInfo.InvariantCulture) ?? "UNKNOWN"}"));
        }
        using var labels = strings.Bind(RefreshLabels);
        async Task SelectAsync()
        {
            selectedPayload = null;
            localFailure = incompleteReasons = omitted = null;
            receiverComplete = null;
            missingPublications = null;
            senderReasons = null;
            senderCleanup = null;
            pressureObservations = null;
            reportFinal = null;
            reportRevision = null;
            dialog.IsPrimaryButtonEnabled = false;
            if (selection.SelectedItem is not ComboBoxItem { Tag: Guid id }) { RefreshLabels(); return; }
            var payload = await worker.ReadAsync(id);
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            var properties = root.EnumerateObject().ToArray();
            if (properties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length)
                throw new FormatException("Duplicate automatic report field.");
            if (root.GetProperty("version").GetInt32() != 2 ||
                root.GetProperty("final").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new FormatException("Unsupported automatic report format.");
            var finalRevision = root.GetProperty("final").GetBoolean();
            int? revision = root.TryGetProperty("revision", out var revisionField) ? revisionField.GetInt32() : null;
            if (revision is < 0 or > 2 || revision is { } ordinal && finalRevision != (ordinal == 2))
                throw new FormatException("Invalid automatic report revision.");
            var cause = root.GetProperty("localFailure").GetInt32();
            if (!Enum.IsDefined((TelemetryLocalFailure)cause))
                throw new FormatException("Invalid local report failure code.");
            var complete = root.GetProperty("receiverComplete").GetBoolean();
            var reasons = root.GetProperty("receiverIncompleteReasons").GetInt32();
            var omissions = long.Parse(root.GetProperty("retentionOmitted").GetString()!,
                NumberStyles.None, CultureInfo.InvariantCulture);
            if (reasons is < 0 or > 1023 ||
                complete && (reasons & ~(int)TelemetryIncompleteReason.PublicationGap) != 0 ||
                !complete && reasons == 0)
                throw new FormatException("Invalid automatic report accounting.");
            long? missing = root.TryGetProperty("missingPublications", out var missingField)
                ? long.Parse(missingField.GetString()!, NumberStyles.None, CultureInfo.InvariantCulture) : null;
            if (missing is { } count &&
                (count > 0) != ((reasons & (int)TelemetryIncompleteReason.PublicationGap) != 0))
                throw new FormatException("Invalid automatic report publication accounting.");
            int? localReasons = root.TryGetProperty("senderIncompleteReasons", out var senderFlags)
                ? senderFlags.GetInt32() : null;
            bool? localCleanup = root.TryGetProperty("senderCleanupSucceeded", out var cleanup) &&
                cleanup.ValueKind != JsonValueKind.Null ? cleanup.GetBoolean() : null;
            if (localReasons is < 0 or > 1023)
                throw new FormatException("Invalid sender report accounting.");
            long? pressures = root.TryGetProperty("localPressureCount", out var pressure)
                ? long.Parse(pressure.GetString()!, NumberStyles.None, CultureInfo.InvariantCulture) : null;
            localFailure = cause;
            receiverComplete = complete;
            missingPublications = missing;
            incompleteReasons = reasons;
            omitted = omissions;
            senderReasons = localReasons;
            senderCleanup = localCleanup;
            pressureObservations = pressures;
            reportFinal = finalRevision;
            reportRevision = revision;
            selectedPayload = payload;
            RefreshLabels();
            dialog.IsPrimaryButtonEnabled = true;
        }
        var loading = false;
        selection.SelectionChanged += async (_, _) =>
        {
            if (loading) return;
            loading = true;
            selection.IsEnabled = false;
            try { await SelectAsync(); }
            catch (Exception error) { RefreshLabels(); Report(error); }
            finally { selection.IsEnabled = true; loading = false; }
        };
        try { await SelectAsync(); }
        catch (Exception error) { RefreshLabels(); Report(error); }
        dialog.IsSecondaryButtonEnabled = ids.Count > 0;
        dialog.PrimaryButtonClick += async (_, click) =>
        {
            click.Cancel = true;
            var deferral = click.GetDeferral();
            dialog.IsPrimaryButtonEnabled = false;
            dialog.IsSecondaryButtonEnabled = false;
            selection.IsEnabled = false;
            try
            {
                var payload = selectedPayload ?? throw new InvalidOperationException("Select a readable report before exporting.");
                var picker = new FileSavePicker { SuggestedFileName = "RedrainCast-incident" };
                picker.FileTypeChoices.Add("JSON", new List<string> { ".json" });
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                var destination = await picker.PickSaveFileAsync();
                if (destination is not null) await FileIO.WriteBytesAsync(destination, payload);
            }
            catch (Exception error) { Report(error); }
            finally
            {
                selection.IsEnabled = true;
                dialog.IsPrimaryButtonEnabled = selectedPayload is not null;
                dialog.IsSecondaryButtonEnabled = selection.Items.Count > 0;
                deferral.Complete();
            }
        };
        dialog.SecondaryButtonClick += async (_, click) =>
        {
            click.Cancel = true;
            var deferral = click.GetDeferral();
            selection.IsEnabled = false;
            dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
            try
            {
                await worker.ClearAsync();
                selection.ItemsSource = Array.Empty<ComboBoxItem>();
                selectedPayload = null;
                localFailure = incompleteReasons = omitted = null;
                receiverComplete = null;
                missingPublications = null;
                senderReasons = null;
                senderCleanup = null;
                pressureObservations = null;
                reportFinal = null;
                reportRevision = null;
                RefreshLabels();
            }
            catch (Exception error)
            {
                dialog.IsSecondaryButtonEnabled = true;
                dialog.IsPrimaryButtonEnabled = selectedPayload is not null;
                Report(error);
            }
            finally { selection.IsEnabled = true; deferral.Complete(); }
        };
        await ShowDialogAsync(dialog);
    }
}
