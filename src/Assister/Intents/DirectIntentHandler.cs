using Assister.Modules.HomeAssistant;
using Assister.Contracts;

namespace Assister.Intents;

public sealed record IntentResult(string Response, string Outcome)
{
    internal LocatorPhone? Phone { get; init; }
}

public sealed class DirectIntentHandler(IHomeAssistantClient HomeAssistant, HomeAssistantStateCache? Cache = null)
{
    public async Task<IntentResult> ExecuteAsync(IntentMatch Intent, EntityResolutionResult Resolution, CancellationToken CancellationToken)
    {
        var Entities = Resolution.Entities;
        if (Intent.Kind == DirectIntentKind.QueryTracker)
        {
            var Snapshot = Cache?.Snapshot();
            if (Snapshot is null || Snapshot.IsStale) { return new("Home Assistant is unavailable.", "unavailable"); }
            var Location = BermudaTracker.Read(Snapshot, Entities.Single());
            return new(Location.Response, "succeeded") { Phone = Location.Phone };
        }
        if (Intent.Kind == DirectIntentKind.RingPhone)
        {
            var Snapshot = Cache?.Snapshot();
            if (Snapshot is null || Snapshot.IsStale) return new("Home Assistant is unavailable.", "unavailable");
            if (Entities is not [var Phone] || LocatorPhone.AvailableService(Snapshot, Phone) is null)
                return new("The Home Assistant app for that phone is unavailable.", "unavailable");
            if (Cache!.Controls.Inspect(Snapshot, Entities).BlockReason is { } Blocked) return new(Blocked, "blocked");
            try
            {
                await HomeAssistant.ControlAsync(new(HomeAssistantAction.RingPhone, [Phone.EntityId]), CancellationToken);
                return new($"I sent a locator alert to {Phone.Name}.", "succeeded");
            }
            catch (HomeAssistantControlBlockedException Error) { return new(Error.Message, "blocked"); }
        }
        if (Entities.Any(Entity => Entity.IsUnavailable)) { return new("That device is unavailable.", "unavailable"); }
        if (Intent.Kind is DirectIntentKind.QueryState or DirectIntentKind.QueryTemperature)
        {
            var Entity = Entities.Single();
            var Value = Entity.State.GetProperty("state").GetString();
            if (Entity.Domain == "fan")
            {
                var Speed = Entity.FanSpeedPercent is { } Percent ? $" at {Percent:0.##} percent speed" : "; its speed is not reported";
                return new($"{Entity.Name} is {Value}{Speed}.", "succeeded");
            }
            var Unit = Entity.State.GetProperty("attributes").TryGetProperty("unit_of_measurement", out var UnitValue) ? UnitValue.GetString() : null;
            InteractionFeedback.Emit("context.selected", new ContextSelection("entity-" + Entity.EntityId, "entity_state", "home_assistant", Entity.Name,
                System.Text.Json.JsonSerializer.Serialize(new { state = Value, unit = Unit }), new { entityId = Entity.EntityId }, 0));
            Unit = Unit switch { "°F" => "degrees Fahrenheit", "°C" => "degrees Celsius", _ => Unit };
            if (Intent.Kind == DirectIntentKind.QueryTemperature
                && double.TryParse(Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var Temperature)
                && double.IsFinite(Temperature))
            {
                var Location = Entity.AreaName ?? Resolution.EffectiveArea;
                return new($"{(Location is null ? "The temperature" : Location + " temperature")} is {Temperature.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)}{(Unit is null ? "" : " " + Unit)}.", "succeeded");
            }
            return new($"{Entity.Name} is {Value}{(Unit is null ? "" : " " + Unit)}.", "succeeded");
        }

        if (Cache is not null && Cache.Controls.Inspect(Cache.Snapshot(), Entities).BlockReason is { } Reason)
            return new(Reason, "blocked");
        if (Intent.Kind == DirectIntentKind.SetColor && Entities.Any(Entity => !Entity.SupportsColor))
            return new(Entities.Count == 1 ? "That light does not support color changes."
                : "At least one of those lights does not support color changes.", "unsupported");
        if (Intent.Kind == DirectIntentKind.SetBrightness && Entities.Any(Entity => !Entity.SupportsBrightness))
        {
            return new("One of those lights does not support brightness control.", "unsupported");
        }

        var Action = Intent.Kind switch
        {
            DirectIntentKind.SetFanSpeed => HomeAssistantAction.SetFanSpeed,
            DirectIntentKind.TurnOn => HomeAssistantAction.TurnOn,
            DirectIntentKind.TurnOff => HomeAssistantAction.TurnOff,
            DirectIntentKind.SetColor => HomeAssistantAction.SetColor,
            DirectIntentKind.SetBrightness => HomeAssistantAction.SetBrightness,
            _ => throw new InvalidOperationException("Unsupported direct intent.")
        };
        if (Intent.Kind == DirectIntentKind.SetFanSpeed && Entities.Any(Entity => !Entity.SupportsFanSpeed))
        {
            return new("That fan does not support percentage speed control.", "unsupported");
        }
        try
        {
            await HomeAssistant.ControlAsync(new(Action, Entities.Select(Entity => Entity.EntityId).ToArray(), Intent.BrightnessPercent, Intent.SpeedPercent, Intent.Color), CancellationToken);
        }
        catch (HomeAssistantControlBlockedException Error) { return new(Error.Message, "blocked"); }
        if (Intent.Kind == DirectIntentKind.SetFanSpeed)
        {
            var Confirmed = Cache?.Snapshot().Entities.Where(Entity => Entities.Any(Target => Target.EntityId == Entity.EntityId)).ToArray();
            return new(Confirmed is { Length: > 0 } && Confirmed.All(Entity => Entity.FanSpeedPercent is not null)
                ? string.Join(" ", Confirmed.Select(Entity => $"{Entity.Name} is set to {Entity.FanSpeedPercent:0.##} percent speed."))
                : "Fan speed command completed.", "succeeded");
        }
        if (Intent.Kind == DirectIntentKind.SetColor) return new($"Set to {Intent.Color}.", "succeeded");
        return new(Intent.Kind == DirectIntentKind.SetBrightness ? $"Set to {Intent.BrightnessPercent} percent." : "Done.", "succeeded");
    }
}
