using Assister.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Assister.Modules.HomeAssistant;

public enum HomeAssistantAction
{
    TurnOn,
    TurnOff,
    SetBrightness,
    SetFanSpeed,
    RingPhone,
    SetColor
}

public sealed record HomeAssistantControl(HomeAssistantAction Action, IReadOnlyList<string> EntityIds, int? BrightnessPercent = null, int? SpeedPercent = null, string? Color = null);
public sealed class HomeAssistantConfirmationException(Exception Inner) : InvalidOperationException("Home Assistant accepted the command, but its final state could not be confirmed. Do not resend automatically.", Inner);

public interface IHomeAssistantClient
{
    Task ControlAsync(HomeAssistantControl Control, CancellationToken CancellationToken);
}

public sealed class HomeAssistantActionClient(HttpClient Http, IConfiguration Configuration,
    HomeAssistantClient Connection, HomeAssistantStateCache Cache) : IHomeAssistantClient
{
    public async Task ControlAsync(HomeAssistantControl Control, CancellationToken CancellationToken)
    {
        using var Trace = RunTracing.Start("Tool · Home Assistant", "Send a validated service action to the resolved devices; never retry state-changing calls.");
        Trace.Detail("action", Control.Action);
        Trace.Detail("entities", string.Join(", ", Control.EntityIds));
        var Snapshot = Cache.Snapshot();
        if (Connection.Status != "Connected" || Snapshot.IsStale)
        {
            throw new InvalidOperationException("Home Assistant is unavailable; no command was sent.");
        }

        if (Control.EntityIds.Count is < 1 or > 64 || Control.EntityIds.Distinct().Count() != Control.EntityIds.Count)
        {
            throw new InvalidOperationException("The control target is invalid.");
        }

        var Targets = Control.EntityIds.Select(Id => Snapshot.Entities.SingleOrDefault(Entity => Entity.EntityId == Id)
            ?? throw new InvalidOperationException("The control target no longer exists.")).ToArray();
        // Recheck the current registry at the last write boundary, even for previously approved plans.
        var (ConfirmationIds, BlockReason) = Cache.Controls.Inspect(Snapshot, Targets);
        if (BlockReason is not null) throw new HomeAssistantControlBlockedException(BlockReason);
        if (Control.Color != null && Control.Action != HomeAssistantAction.SetColor)
            throw new InvalidOperationException("Only a light color command accepts a color.");
        if (Control.Action == HomeAssistantAction.RingPhone)
        {
            if (Targets.Length != 1 || Control.BrightnessPercent is not null || Control.SpeedPercent is not null
                || LocatorPhone.AvailableService(Snapshot, Targets[0]) is not { } Notify)
                throw new InvalidOperationException("The phone locator is unavailable.");

            // Companion restores the alarm volume after speaking. Never change ringer mode.
            await PostAsync("notify", Notify, new
            {
                message = "TTS",
                data = new { ttl = 0, priority = "high", media_stream = "alarm_stream_max",
                    tts_text = "Hey! I'm over here! Follow my voice to find your phone. I'm right here!" }
            }, CancellationToken);
            // A notify timestamp cannot confirm that the handset actually played audio.
            Trace.Detail("commandAccepted", true);
            Trace.Complete("sent");
            return;
        }
        var Domain = Targets[0].Domain;
        if (Domain is not ("light" or "switch" or "fan") || Targets.Any(Entity => Entity.Domain != Domain || Entity.IsUnavailable))
        {
            throw new InvalidOperationException("The control target is unsupported or unavailable.");
        }

        var Service = Control.Action switch
        {
            HomeAssistantAction.TurnOn when Control.BrightnessPercent is null && Control.SpeedPercent is null => "turn_on",
            HomeAssistantAction.TurnOff when Control.BrightnessPercent is null && Control.SpeedPercent is null => "turn_off",
            HomeAssistantAction.SetFanSpeed when Domain == "fan" && Control.BrightnessPercent is null && Control.SpeedPercent is >= 0 and <= 100
                && Targets.All(Entity => Entity.SupportsFanSpeed) => "set_percentage",
            HomeAssistantAction.SetColor when Domain == "light" && Control.BrightnessPercent is null && Control.SpeedPercent is null
                && LightColors.Supports(Control.Color) && Snapshot.Entities.Where(Entity => ConfirmationIds.Contains(Entity.EntityId))
                    .All(Entity => Entity.SupportsColor && !Entity.IsUnavailable) => "turn_on",
            HomeAssistantAction.SetBrightness when Domain == "light" && Control.BrightnessPercent is >= 0 and <= 100
                && Control.SpeedPercent is null && Targets.All(Entity => Entity.SupportsBrightness) => Control.BrightnessPercent == 0 ? "turn_off" : "turn_on",
            _ => throw new InvalidOperationException("The requested control is unsupported.")
        };
        if (Snapshot.Services.ValueKind != JsonValueKind.Object || !Snapshot.Services.TryGetProperty(Domain, out var Services)
            || !Services.TryGetProperty(Service, out _))
        {
            throw new InvalidOperationException("Home Assistant does not advertise this action.");
        }

        var Data = new Dictionary<string, object> { ["entity_id"] = Control.EntityIds };
        if (Control.Action == HomeAssistantAction.SetColor) Data["rgb_color"] = LightColors.Rgb(Control.Color!);
        if (Control.Action == HomeAssistantAction.SetFanSpeed) { Data["percentage"] = Control.SpeedPercent!.Value; }
        if (Control.Action == HomeAssistantAction.SetBrightness && Control.BrightnessPercent > 0)
        {
            Data["brightness_pct"] = Control.BrightnessPercent.Value;
        }

        // Some integrations store a percentage while powered off. Confirm power
        // first, without cycling running fans or powering up a zero-speed target.
        if (Control.Action == HomeAssistantAction.SetFanSpeed && Control.SpeedPercent > 0)
        {
            var Off = Targets.Where(Entity => Entity.State.GetProperty("state").GetString() == "off")
                .Select(Entity => Entity.EntityId).ToArray();
            if (Off.Length > 0)
            {
                await ControlAsync(new(HomeAssistantAction.TurnOn, Off), CancellationToken);
                Trace.Detail("poweredOn", Off);
                // A registry update may have arrived while waiting for the power readback.
                var Current = Cache.Snapshot();
                var Fans = Current.Entities.Where(Item => Control.EntityIds.Contains(Item.EntityId)).ToArray();
                if (Current.IsStale || Fans.Length != Targets.Length)
                    throw new InvalidOperationException("The fan targets could not be verified after power-on.");
                (ConfirmationIds, BlockReason) = Cache.Controls.Inspect(Current, Fans);
                if (BlockReason is not null) throw new HomeAssistantControlBlockedException(BlockReason);
            }
        }

        await PostAsync(Domain, Service, Data, CancellationToken);
        Trace.Detail("commandAccepted", true);
        using var ConfirmationTimeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        ConfirmationTimeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(Configuration.GetValue<double?>("HomeAssistant:ConfirmationTimeoutSeconds") ?? 15, 0.1, 30)));
        // A successful service response only accepts the command. Read back the requested state
        // before either direct intents or LLM tools are allowed to claim completion.
        var Pending = ConfirmationIds;
        var Observations = new Dictionary<string, object>();
        Trace.Detail("requestedColor", Control.Color);
        Trace.Detail("requestedSpeedPercent", Control.SpeedPercent);
        Trace.Detail("requestedBrightnessPercent", Control.BrightnessPercent);
        try
        {
        while (Pending.Count > 0)
        {
            foreach (var Id in Pending.ToArray())
            {
                using var Readback = new HttpRequestMessage(HttpMethod.Get,
                    new Uri(new Uri(Configuration["HomeAssistant:Url"]!), $"api/states/{Uri.EscapeDataString(Id)}"));
                Readback.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Configuration["HomeAssistant:Token"]);
                using var StateResponse = await Http.SendAsync(Readback, HttpCompletionOption.ResponseHeadersRead, ConfirmationTimeout.Token);
                if (!StateResponse.IsSuccessStatusCode) { throw new InvalidOperationException("The device state could not be confirmed."); }
                await using var StateStream = await StateResponse.Content.ReadAsStreamAsync(ConfirmationTimeout.Token);
                using var State = await JsonDocument.ParseAsync(StateStream, cancellationToken: ConfirmationTimeout.Token);
                var Root = State.RootElement;
                Observations[Id] = new {
                    power = Root.TryGetProperty("state", out var Power) ? Power.Clone() : (JsonElement?)null,
                    color = Root.TryGetProperty("attributes", out var Light) && Light.TryGetProperty("rgb_color", out var Rgb) ? Rgb.Clone() : (JsonElement?)null,
                    speed = Root.TryGetProperty("attributes", out var Attributes) && Attributes.TryGetProperty("percentage", out var Speed) ? Speed.Clone() : (JsonElement?)null,
                    percentageStep = Root.TryGetProperty("attributes", out var Attr) && Attr.TryGetProperty("percentage_step", out var Step) ? Step.Clone() : (JsonElement?)null
                };
                if (Matches(Control, State.RootElement))
                {
                    if (Domain == "fan") { Cache.ApplyEvent(JsonSerializer.SerializeToElement(new { entity_id = Id, new_state = State.RootElement })); }
                    Pending.Remove(Id);
                }
            }
            if (Pending.Count > 0) { await Task.Delay(200, ConfirmationTimeout.Token); }
        }
        }
        catch (Exception Error) when (!CancellationToken.IsCancellationRequested && Error is OperationCanceledException or HttpRequestException or InvalidOperationException or JsonException or IOException)
        {
            Trace.Detail("stateConfirmed", false);
            Trace.Detail("pendingEntities", Pending.ToArray());
            Trace.Detail("lastObservedStates", Observations);
            Trace.Complete("accepted-unconfirmed");
            throw new HomeAssistantConfirmationException(Error);
        }
        Trace.Detail("lastObservedStates", Observations);
        Trace.Detail("stateConfirmed", true);
        Trace.Complete();
    }

    private async Task PostAsync(string Domain, string Service, object Data, CancellationToken CancellationToken)
    {
        using var Request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(new Uri(Configuration["HomeAssistant:Url"]!), $"api/services/{Domain}/{Service}"));
        Request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Configuration["HomeAssistant:Token"]);
        Request.Content = new StringContent(JsonSerializer.Serialize(Data), Encoding.UTF8, "application/json");
        using var Timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        Timeout.CancelAfter(TimeSpan.FromSeconds(10));
        // State-changing calls are never retried: a lost response does not prove the action failed.
        using var Response = await Http.SendAsync(Request, HttpCompletionOption.ResponseHeadersRead, Timeout.Token);
        if (!Response.IsSuccessStatusCode)
            throw new InvalidOperationException("Home Assistant rejected the command.");
    }

    private static bool Matches(HomeAssistantControl Control, JsonElement State)
    {
        var Expected = Control.Action == HomeAssistantAction.TurnOff
            || Control.Action == HomeAssistantAction.SetFanSpeed && Control.SpeedPercent == 0
            || Control.Action == HomeAssistantAction.SetBrightness && Control.BrightnessPercent == 0 ? "off" : "on";
        if (!State.TryGetProperty("state", out var Power) || Power.GetString() != Expected) { return false; }
        if (Control.Action == HomeAssistantAction.SetColor) return LightColors.Matches(Control.Color!, State);
        if (Control.Action == HomeAssistantAction.SetFanSpeed && Control.SpeedPercent > 0)
        {
            if (!State.TryGetProperty("attributes", out var FanAttributes)) { return false; }
            var ExpectedSpeed = (double)Control.SpeedPercent.Value;
            if (FanAttributes.TryGetProperty("percentage_step", out var StepValue) && StepValue.ValueKind == JsonValueKind.Number
                && StepValue.TryGetDouble(out var Step) && double.IsFinite(Step) && Step is > 0 and <= 100)
            {
                ExpectedSpeed = Math.Min(100, Math.Ceiling(ExpectedSpeed / Step - 1e-9) * Step);
            }
            return FanAttributes.TryGetProperty("percentage", out var Percentage) && Percentage.ValueKind == JsonValueKind.Number
                && Percentage.TryGetDouble(out var ActualSpeed) && double.IsFinite(ActualSpeed)
                && Math.Abs(ActualSpeed - ExpectedSpeed) <= 0.5;
        }
        return Control.Action != HomeAssistantAction.SetBrightness || Control.BrightnessPercent == 0
            || State.TryGetProperty("attributes", out var Attributes) && Attributes.TryGetProperty("brightness", out var Brightness)
            && Brightness.TryGetInt32(out var Actual) && Math.Abs(Actual - Control.BrightnessPercent!.Value * 255.0 / 100) <= 2;
    }
}
