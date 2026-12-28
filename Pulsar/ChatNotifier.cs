using System;
using Dalamud.Game.Text.SeStringHandling;
using Pulsar.Windows;

namespace Pulsar;

/// <summary>Prints consistently formatted Pulsar messages to the in-game chat and corner toast overlay.</summary>
internal static class ChatNotifier
{
    // from `/xldata` -> UIColor
    private const ushort PulsarNameColor = 48;   // purple
    private const ushort InformationColor = 504; // green
    private const ushort WarningColor = 31;      // yellow

    internal static Action<ToastKind, string, string>? ToastSink { get; set; }

    public static void Information(string heading, string message)
    {
        ToastSink?.Invoke(ToastKind.Info, heading, message);
        Print(builder => builder.AddUiForeground(heading, InformationColor).AddText(message));
    }

    public static void Warning(string heading, string message)
    {
        ToastSink?.Invoke(ToastKind.Warning, heading, message);
        Print(builder => builder.AddUiForeground(heading, WarningColor).AddText(message));
    }

    private static void Print(Action<SeStringBuilder> build)
    {
        _ = Plugin.Framework.RunOnFrameworkThread(() =>
        {
            try
            {
                var builder = new SeStringBuilder().AddUiForeground("[Pulsar] ", PulsarNameColor);
                build(builder);
                Plugin.Chat.Print(builder.BuiltString);
            }
            catch (Exception e)
            {
                Plugin.Log.Error(e, "Failed to print Pulsar chat notification");
            }
        });
    }
}
