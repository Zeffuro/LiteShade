using System;
using System.Linq;
using Dalamud.Game.Command;
using Dalamud.Plugin.Services;
using LiteShade.Helpers;
using LiteShade.Configuration;
using LiteShade.Configuration.Persistence;

namespace LiteShade.Commands;

internal sealed class CommandHandler : IDisposable
{
    private const string Command = "/liteshade";

    public CommandHandler()
    {
        ICommandManager.Get().AddHandler(Command, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open LiteShade. Options: status, profile <name>, next, previous, auto, toggle.",
        });
    }

    public void Dispose() => ICommandManager.Get().RemoveHandler(Command);

    private static void OnCommand(string command, string arguments)
    {
        var parts = arguments.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            PluginState.ConfigWindow.Toggle();
            return;
        }

        var profiles = PluginState.ProfileService;
        switch (parts[0].ToLowerInvariant())
        {
            case "status":
                Print($"Colour: {PluginState.ColorFilter?.Status ?? "Unavailable"}. Depth of field: {PluginState.DepthOfField?.Status ?? "Unavailable"}. Vignette: {PluginState.Vignette?.Status ?? "Unavailable"}.");
                break;
            case "toggle":
                PluginState.Config.Enabled = !PluginState.Config.Enabled;
                ConfigRepository.Save(PluginState.Config);
                profiles?.Refresh();
                Print(PluginState.Config.Enabled ? "Enabled." : "Disabled.");
                break;
            case "auto":
                profiles?.SetOverride(null);
                Print("Profile override cleared.");
                break;
            case "next":
                CycleFavourite(1);
                break;
            case "previous":
                CycleFavourite(-1);
                break;
            case "profile" when parts.Length == 2:
                var name = parts[1].Trim();
                var matches = PluginState.Config.Profiles.Where(profile => profile.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1)
                {
                    Print(matches.Length == 0 ? $"Profile not found: {name}" : $"More than one profile is named {name}. Rename one first.");
                    break;
                }

                UseProfile(matches[0]);
                break;
            default:
                Print("Use /liteshade [status | profile <name> | next | previous | auto | toggle].");
                break;
        }
    }

    private static void CycleFavourite(int direction)
    {
        var favourites = PluginState.Config.Profiles.Where(profile => PluginState.Config.FavoriteProfiles.Contains(profile.Id)).ToArray();
        if (favourites.Length == 0)
        {
            Print("No favourite profiles. Star a profile first.");
            return;
        }

        var current = Array.FindIndex(favourites, profile => profile.Id == PluginState.ProfileService?.Selection.ProfileId);
        var next = current < 0 ? direction > 0 ? 0 : favourites.Length - 1 : (current + direction + favourites.Length) % favourites.Length;
        UseProfile(favourites[next]);
    }

    private static void UseProfile(ColorProfile profile)
    {
        if (PluginState.ProfileService?.SetOverride(profile.Id) == true)
        {
            Print($"Profile: {profile.Name}. Use /liteshade auto to clear the override."
                + (PluginState.Config.Enabled ? string.Empty : " LiteShade is disabled."));
        }
    }

    private static void Print(string message) => IChatGui.Get().Print(message, "LiteShade");
}
