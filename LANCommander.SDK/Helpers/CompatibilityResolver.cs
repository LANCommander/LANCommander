using System;
using System.Collections.Generic;
using System.Linq;
using LANCommander.SDK.Compatibility;
using LANCommander.SDK.Enums;
using LANCommander.SDK.Models;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace LANCommander.SDK.Helpers
{
    /// <summary>
    /// Describes a compatibility runtime ("shim") attached to a game — a redistributable whose option
    /// schema declares a <see cref="OptionSchema.CommandTemplate"/> that rewrites the launch (e.g. umu/Proton).
    /// </summary>
    public class ShimInfo
    {
        public Guid RedistributableId { get; set; }
        public string Name { get; set; }
        public RuntimePlatform GuestPlatforms { get; set; }
        public bool HasCommandTemplate { get; set; }

        /// <summary>
        /// Friendly label used when disambiguating actions in the UI. Falls back to the redistributable name.
        /// </summary>
        public string Label { get; set; }
    }

    /// <summary>
    /// Determines whether a game action can run on the current runtime, either natively or by being bridged
    /// through an attached compatibility runtime. Centralizes the option-schema parsing so action selection
    /// and launch stay consistent.
    /// </summary>
    public static class CompatibilityResolver
    {
        /// <summary>
        /// Identifies the launcher's own Proton runtime among a game's shims. It is no redistributable, so
        /// no redistributable has this ID.
        /// </summary>
        public static readonly Guid WineShimId = new("6f1c2a8e-4b1d-4e0a-9c55-2d6b8f0e7a31");

        /// <summary>The shim for the launcher's own Proton runtime, which bridges Windows actions.</summary>
        public static ShimInfo CreateWineShim() => new()
        {
            RedistributableId = WineShimId,
            Name = "Proton",
            Label = "Proton",
            GuestPlatforms = RuntimePlatform.Windows,
            HasCommandTemplate = true,
        };

        /// <summary>Whether this is the launcher's own Proton runtime rather than a redistributable.</summary>
        public static bool IsWineShim(ShimInfo shim) => shim?.RedistributableId == WineShimId;

        /// <summary>
        /// The platforms an action runs on. An action with none declared runs everywhere, except one that
        /// starts a Windows executable, which only runs on Windows: games set up before actions had
        /// platforms would otherwise be started as-is on other systems.
        /// </summary>
        public static RuntimePlatform GetEffectivePlatforms(RuntimePlatform platforms, string path)
        {
            if (platforms != RuntimePlatform.None || String.IsNullOrWhiteSpace(path))
                return platforms;

            var trimmed = path.Trim().Trim('"');

            foreach (var extension in WindowsExecutableExtensions)
            {
                if (trimmed.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                    return RuntimePlatform.Windows;
            }

            return platforms;
        }

        /// <inheritdoc cref="GetEffectivePlatforms(RuntimePlatform, string)"/>
        public static RuntimePlatform GetEffectivePlatforms(Models.Manifest.Action action)
            => action == null ? RuntimePlatform.None : GetEffectivePlatforms(action.Platforms, action.Path);

        /// <summary>
        /// The platforms an action runs on, as far as choosing how to run it goes: with the launcher's own
        /// Proton runtime among the shims, an untagged Windows executable is a Windows action for it to
        /// bridge; without it, untagged actions keep running everywhere, as they always have.
        /// </summary>
        public static RuntimePlatform GetPlatforms(Models.Manifest.Action action, IReadOnlyList<ShimInfo> shims)
        {
            if (action == null)
                return RuntimePlatform.None;

            return shims != null && shims.Any(IsWineShim) ? GetEffectivePlatforms(action) : action.Platforms;
        }

        private static readonly string[] WindowsExecutableExtensions = [".exe", ".bat", ".cmd", ".com", ".msi", ".lnk"];

        /// <summary>
        /// Parses the shim redistributables attached to a game manifest, led by the launcher's own Proton
        /// runtime when <paramref name="wine"/> is given, so it bridges Windows actions before any
        /// redistributable does.
        /// </summary>
        public static IReadOnlyList<ShimInfo> GetShims(Models.Manifest.Game manifest, WineEnvironment wine)
        {
            var shims = GetShims(manifest);

            if (wine == null)
                return shims;

            return new[] { CreateWineShim() }.Concat(shims).ToList();
        }

        /// <summary>
        /// Whether the game plays through WINE: its play actions only run on this host by being bridged,
        /// and the launcher's own Proton runtime bridges them. Its saves and scripts then belong to its
        /// WINE prefix, as Windows ones.
        /// </summary>
        public static bool IsBridgedThroughWine(Models.Manifest.Game manifest, IReadOnlyList<ShimInfo> shims)
        {
            if (manifest?.Actions == null || shims == null || !shims.Any(IsWineShim))
                return false;

            var playActions = manifest.Actions
                .Where(a => a.Type is ActionType.Primary or ActionType.Secondary)
                .ToList();

            if (playActions.Count == 0 || playActions.Any(a => IsNativelyRunnable(GetEffectivePlatforms(a))))
                return false;

            return playActions.Any(a => IsWineShim(GetBridge(GetEffectivePlatforms(a), shims)));
        }

        /// <summary>
        /// Parses the shim redistributables (those with a non-empty option schema) attached to a game manifest.
        /// </summary>
        public static IReadOnlyList<ShimInfo> GetShims(Models.Manifest.Game manifest)
        {
            if (manifest?.Redistributables == null)
                return Array.Empty<ShimInfo>();

            var deserializer = new DeserializerBuilder()
                .WithNamingConvention(PascalCaseNamingConvention.Instance)
                .WithTypeConverter(new OptionChoiceYamlConverter())
                .IgnoreUnmatchedProperties()
                .Build();

            var shims = new List<ShimInfo>();

            foreach (var redistributable in manifest.Redistributables)
            {
                if (string.IsNullOrWhiteSpace(redistributable.OptionSchema))
                    continue;

                OptionSchema schema;

                try
                {
                    schema = deserializer.Deserialize<OptionSchema>(redistributable.OptionSchema);
                }
                catch
                {
                    // A schema that can't be parsed can't bridge anything; skip it.
                    continue;
                }

                if (schema == null)
                    continue;

                shims.Add(new ShimInfo
                {
                    RedistributableId = redistributable.Id,
                    Name = redistributable.Name,
                    GuestPlatforms = schema.GuestPlatforms,
                    HasCommandTemplate = !string.IsNullOrWhiteSpace(schema.CommandTemplate),
                    Label = !string.IsNullOrWhiteSpace(schema.DisplayName) ? schema.DisplayName : redistributable.Name,
                });
            }

            return shims;
        }

        /// <summary>
        /// True when the action's target platform includes the current runtime (or is unspecified).
        /// </summary>
        public static bool IsNativelyRunnable(RuntimePlatform actionPlatforms)
        {
            return EnvironmentHelper.SupportsCurrentRuntime(actionPlatforms);
        }

        /// <summary>
        /// Returns the shim that can bridge this action onto the current runtime, or null when the action is
        /// natively runnable or no attached shim can bridge it.
        /// </summary>
        public static ShimInfo GetBridge(RuntimePlatform actionPlatforms, IReadOnlyList<ShimInfo> shims)
        {
            if (shims == null || shims.Count == 0)
                return null;

            // Natively runnable actions never need a bridge.
            if (IsNativelyRunnable(actionPlatforms))
                return null;

            return shims.FirstOrDefault(shim =>
                shim.HasCommandTemplate &&
                (shim.GuestPlatforms == RuntimePlatform.None || (shim.GuestPlatforms & actionPlatforms) != 0));
        }

        /// <summary>
        /// True when the shim's command template should wrap the action at launch. An action with no declared
        /// platform keeps the legacy behavior of always being wrapped; otherwise only the shim that bridges the
        /// action onto this runtime applies, so native actions (e.g. a Linux build on Linux) launch unwrapped.
        /// </summary>
        public static bool ShouldWrap(RuntimePlatform actionPlatforms, Guid redistributableId, IReadOnlyList<ShimInfo> shims)
        {
            if (actionPlatforms == RuntimePlatform.None)
                return true;

            return GetBridge(actionPlatforms, shims)?.RedistributableId == redistributableId;
        }

        /// <summary>
        /// True when the action can run on the current runtime, either natively or via an attached shim.
        /// </summary>
        public static bool CanRunOnCurrentRuntime(RuntimePlatform actionPlatforms, IReadOnlyList<ShimInfo> shims)
        {
            return IsNativelyRunnable(actionPlatforms) || GetBridge(actionPlatforms, shims) != null;
        }
    }
}
