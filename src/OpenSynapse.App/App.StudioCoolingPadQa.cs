#if DEBUG
using System.Text.Json;
using OpenSynapse.App.ViewModels;
using OpenSynapse.Core.Diagnostics;
using OpenSynapse.Core.Lighting;
using OpenSynapse.Windows.Devices;
using OpenSynapse.Windows.Lighting;
using OpenSynapse.Windows.Protocols;

namespace OpenSynapse.App;

public partial class App
{
    private async Task RunStudioCoolingPadQaAsync(string output)
    {
        var checks = new List<string>();
        void Check(bool pass, string name)
        {
            if (!pass) throw new InvalidOperationException(name);
            checks.Add(name);
        }

        try
        {
            // Exercise discovery, the real strip codec and Studio together without opening HID.
            var key = "usb-parent:pad-A";
            var failProbe = false;
            var failWrite = false;
            var diagnostics = new List<string>();
            byte[] effect = [0, 1, 4, 2, 40, 0];
            var writes = 0;
            byte[] Reply(byte[] request)
            {
                if (request[7] == 0x0D && failProbe)
                {
                    failProbe = false;
                    throw new IOException("QA rediscovery");
                }
                if (request[7] == 0x0F && request[8] == 2)
                {
                    if (failWrite)
                    {
                        failWrite = false;
                        throw new IOException("QA strip failure");
                    }
                    writes++;
                    effect = request[9..(9 + request[6])];
                }
                byte[] args = (request[7], request[8]) switch
                {
                    (0x0D, 0x81) => [1, 5, 24],
                    (0x0D, 0x90) => [request[9], 0, 24],
                    (0x0F, 0x80) => [1, 0, 0, 0, 0],
                    (0x0F, 0x81) => [1, 1, 2, 3, 4],
                    (0x0F, 0x04 or 0x84) => [0, 1, 153],
                    (0x0F, 0x02 or 0x82) => effect,
                    _ => throw new Exception("Unexpected cooling-pad command"),
                };
                request[1] = 2;
                request[6] = (byte)args.Length;
                args.CopyTo(request, 9);
                request[89] = RazerFeatureReport.CalculateCrc(request);
                return request;
            }

            var transport = new RazerHidDeviceViewModel.KeyboardAutoApplyQaTransport(Reply);
            var pathOnly = new RazerCoolingPadService(transport, "qa-path", TimeSpan.Zero) { PhysicalDeviceKey = "qa-path" };
            var target = new RazerCoolingPadStudioTarget("qa", pathOnly, "pad");
            Check(target.Matches(pathOnly) && !target.Matches(new RazerCoolingPadService(transport, "qa-path", TimeSpan.Zero)
                { PhysicalDeviceKey = "qa-path" }), "A HID path alone cannot transfer ownership");
            RazerCoolingPadService? live = null;
            using var pad = new RazerCoolingPadViewModel(_ => Task.FromResult(live = key.Length == 0 ? null :
                new RazerCoolingPadService(transport, "qa-path", TimeSpan.Zero, diagnostics.Add) { PhysicalDeviceKey = key }));
            await pad.RefreshAsync();
            var first = live!;
            await using var router = pad.CreateStudioRouter();
            await router.ApplyAsync(TimeSpan.Zero);
            Check(writes == 0, "No frame before the first Studio snapshot");
            router.Update(_ => [new StudioLayerRender(new StudioEffectParams
                { Effect = StudioEffectKind.Solid, Primary = new StudioRgb(0, 255, 0) }, null, 100, StudioBlendMode.Normal)]);
            await router.ApplyAsync(TimeSpan.Zero);
            await router.ApplyAsync(TimeSpan.FromSeconds(1));
            Check(writes == 1 && effect is [0, 1, 1, 0, 0, 1, 0, 255, 0] && pad.IsStudioOwned && !pad.CanSelectLighting,
                "One verified colour, no duplicate or competing card edit");
            Check(diagnostics.Any(line => line.Contains("class=0x0F")) == LocalDiagnosticLog.TraceSuccessfulHidRequests &&
                diagnostics.Any(line => line.Contains("class=0x0D")), "Only trace mode logs routine lighting requests; fan logs remain");
            failProbe = true;
            await pad.RefreshAsync();
            await router.ApplyAsync(TimeSpan.FromSeconds(2));
            Check(first != live && first.LightingRetired && pad.IsStudioOwned && writes == 2,
                "Rediscovery re-arms the same pad without dropping ownership");
            var before = transport.Requests.Count;
            try { await first.SetLightingAsync(60, 3, 0, 0, []); }
            catch (OperationCanceledException) when (first.LightingRetired) { }
            Check(before == transport.Requests.Count, "Retired service sends neither a write nor a rollback");
            failWrite = true;
            await router.SetTargetsAsync([]);
            Check(pad.IsStudioOwned && diagnostics.Any(line => line.Contains("command=0x02: QA strip failure")),
                "Failed restoration is logged and kept for retry");
            await router.RefreshAsync();
            Check(effect is [0, 1, 4, 2, 40, 0] && pad.CanSelectLighting && pad.LightingBrightness == 60,
                "Deselection restores the original wave, direction, speed and brightness");

            await router.SetTargetsAsync(null);
            await router.ApplyAsync(TimeSpan.FromSeconds(3));
            var lastFrame = effect;
            key = "";
            failProbe = true;
            await pad.RefreshAsync();
            await router.StopAsync();
            var atStop = writes;
            key = "usb-parent:pad-B";
            effect = [0, 1, 3, 0, 0, 0];
            await pad.RefreshAsync();
            Check(writes == atStop && pad.CanSelectLighting, "A different pad reusing the path receives no restoration");
            key = "usb-parent:PAD-A";
            effect = lastFrame;
            failProbe = true;
            await pad.RefreshAsync();
            Check(writes == atStop + 1 && effect is [0, 1, 4, 2, 40, 0] && !router.OwnedInstanceIds.Any(),
                "Offline Stop hands the strip back when the original pad returns");
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { status = "passed", checks }));
        }
        catch (Exception error)
        {
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { status = "failed", checks, error = error.ToString() }));
        }
        finally { Exit(); }
    }
}
#endif
