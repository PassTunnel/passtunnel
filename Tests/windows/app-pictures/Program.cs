using Avalonia;
using Avalonia.Headless;
using Avalonia.Media;
using PassTunnel.App.Pictures;

// dotnet run --project Tests/windows/app-pictures -- FOLDER [WORD]
// Draws all pictures, or those with WORD in their name, and prints what the checks find. Fails if they find something.
if (args.Length == 0)
{
    Console.Error.WriteLine("Which folder do the pictures go to?");
    return 2;
}
AppBuilder.Configure<PassTunnel.App.App>()
    .UseSkia()
    .UseHarfBuzz()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false, OverlayPopups = true })
    .WithInterFont()
    .SetupWithoutStarting();

// The fonts of Windows are not on other systems. Inter is a little wider than Segoe UI: what fits here fits there.
if (!OperatingSystem.IsWindows())
{
    var resources = Application.Current!.Resources;
    resources["TextFont"] = resources["DisplayFont"] = new FontFamily("fonts:Inter#Inter");
    resources["MonoFont"] = new FontFamily("Menlo, DejaVu Sans Mono, Consolas");
}

Directory.CreateDirectory(args[0]);
var word = args.ElementAtOrDefault(1) ?? "";
var isFine = Checks.Fonts();
isFine &= Checks.Contrast();
isFine &= Checks.Drops();
foreach (var picture in Scenes.All.Where(picture => picture.Name.Contains(word)))
    isFine &= Pictures.Draw(picture, args[0]);
if (word == "") Pictures.DrawOverviews(args[0]);
return isFine ? 0 : 1;
