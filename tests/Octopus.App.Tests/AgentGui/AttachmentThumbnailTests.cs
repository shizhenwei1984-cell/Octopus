using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Tests.Files;
using TKCode.Arc.Icons.Lucide;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>Picture attachments are thumbnail cards in the composer and in sent messages; every other attachment keeps its icon + name pill.</summary>
public sealed class AttachmentThumbnailTests
{
    private static AcpPromptAttachment Image(int width, int height, string name = "shot.png", string path = "") => new()
    {
        Kind = "image",
        Path = path,
        DisplayName = name,
        MimeType = "image/png",
        Base64Data = Convert.ToBase64String(TestImages.Png(width, height)),
    };

    [AvaloniaFact]
    public async Task Composer_image_chip_gets_a_small_thumbnail_and_can_open_full_size()
    {
        var chip = AttachmentChipViewModel.Removable(Image(1600, 900), _ => { });
        Assert.True(chip.ShowPlainChip, "the pill shows until the thumbnail is decoded");
        Assert.False(chip.HasThumbnail);

        await WaitAsync(chip);

        Assert.True(chip.HasThumbnail);
        Assert.False(chip.ShowPlainChip);
        var thumbnail = Assert.IsType<Bitmap>(chip.Thumbnail);
        Assert.Equal(new PixelSize(AttachmentChipViewModel.ThumbnailMaxSidePx, 72), thumbnail.PixelSize);
        Assert.True(chip.CanRemove);
        Assert.True(chip.CanPreview);

        using var original = await chip.LoadOriginalAsync();
        Assert.Equal(new PixelSize(1600, 900), Assert.IsType<Bitmap>(original!.Image).PixelSize);
        // The viewer's decode going away leaves the thumbnail alone.
        Assert.Same(thumbnail, chip.Thumbnail);
    }

    [AvaloniaFact]
    public async Task Portrait_and_tiny_pictures_keep_their_aspect_and_are_never_enlarged()
    {
        var portrait = AttachmentChipViewModel.Removable(Image(600, 1200), _ => { });
        var tiny = AttachmentChipViewModel.Removable(Image(40, 30), _ => { });
        await WaitAsync(portrait);
        await WaitAsync(tiny);

        Assert.Equal(new PixelSize(64, AttachmentChipViewModel.ThumbnailMaxSidePx), portrait.Thumbnail!.PixelSize);
        Assert.Equal(new PixelSize(40, 30), tiny.Thumbnail!.PixelSize);
    }

    [AvaloniaTheory]
    [InlineData("file", "/work/notes.md")]
    [InlineData("folder", "/work/src")]
    [InlineData("session", "s-1")]
    [InlineData("agent", "claude")]
    public async Task Non_image_attachments_keep_the_existing_pill(string kind, string path)
    {
        var attachment = new AcpPromptAttachment { Kind = kind, Path = path, DisplayName = path, TextContent = kind == "file" ? "ctx" : null };
        var chip = AttachmentChipViewModel.Removable(attachment, _ => { });
        await WaitAsync(chip);

        Assert.False(chip.HasThumbnail);
        Assert.True(chip.ShowPlainChip);
        Assert.False(chip.CanPreview);
        Assert.Null(chip.Thumbnail);
        Assert.NotEqual(LucideIconKind.Image, chip.Icon);
        Assert.Equal(kind == "file", chip.HasContext);
        Assert.True(chip.CanRemove);
    }

    [AvaloniaFact]
    public async Task Image_that_cannot_be_decoded_or_has_nothing_local_stays_a_pill()
    {
        var garbage = AttachmentChipViewModel.Removable(
            new AcpPromptAttachment { Kind = "image", DisplayName = "bad.png", Base64Data = Convert.ToBase64String([1, 2, 3, 4, 5]) }, _ => { });
        var notBase64 = AttachmentChipViewModel.Removable(
            new AcpPromptAttachment { Kind = "image", DisplayName = "bad.png", Base64Data = "!!! not base64 !!!" }, _ => { });
        var remoteUri = new AttachmentChipViewModel(new AcpPromptAttachment { Kind = "image", Path = "https://example.com/a.png", DisplayName = "a.png" });
        var relative = new AttachmentChipViewModel(new AcpPromptAttachment { Kind = "image", Path = "images/a.png", DisplayName = "a.png" });
        var missing = new AttachmentChipViewModel(new AcpPromptAttachment { Kind = "image", Path = Path.Combine(Path.GetTempPath(), "nope-" + Guid.NewGuid().ToString("N") + ".png") });

        foreach (var chip in new[] { garbage, notBase64, remoteUri, relative, missing }) await WaitAsync(chip);

        Assert.All(new[] { garbage, notBase64, remoteUri, relative, missing }, chip =>
        {
            Assert.True(chip.ShowPlainChip);
            Assert.False(chip.HasThumbnail);
            Assert.Equal(LucideIconKind.Image, chip.Icon);
        });
        Assert.False(AttachmentChipViewModel.CanHaveThumbnail(remoteUri.Attachment));
        Assert.False(AttachmentChipViewModel.CanHaveThumbnail(relative.Attachment));
    }

    [AvaloniaFact]
    public async Task Image_path_without_inline_data_is_never_read_from_disk()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "photo.png");
        File.WriteAllBytes(path, TestImages.Png(800, 400));
        var withPath = new AcpPromptAttachment { Kind = "image", Path = path, DisplayName = "photo.png" };

        // A rooted path is not trust: it may have come from a remote host or an agent, so every route leaves a plain pill.
        var composer = AttachmentChipViewModel.Removable(withPath, _ => { });
        var plain = new AttachmentChipViewModel(withPath);
        var sent = AttachmentChipViewModel.ForSentMessage(withPath);
        var sentTrusted = AttachmentChipViewModel.ForSentMessage(withPath, trustLocalFile: true);
        foreach (var chip in new[] { composer, plain, sent, sentTrusted })
        {
            await WaitAsync(chip);
            Assert.True(chip.ShowPlainChip);
            Assert.False(chip.HasThumbnail);
            Assert.False(chip.CanPreview);
            Assert.False(chip.HoldsOriginalSource);
        }
        Assert.False(AttachmentChipViewModel.CanHaveThumbnail(withPath));
    }

    [AvaloniaTheory]
    [InlineData(@"\\attacker.example\share\evil.png")]
    [InlineData("//attacker.example/share/evil.png")]
    [InlineData(@"\\?\C:\Windows\win.png")]
    [InlineData("file:///etc/passwd.png")]
    public async Task Network_and_device_paths_never_make_a_thumbnail_or_a_read(string path)
    {
        var attachment = new AcpPromptAttachment { Kind = "image", Path = path, DisplayName = path, Base64Data = "" };
        var chip = AttachmentChipViewModel.ForSentMessage(attachment, trustLocalFile: true);
        await WaitAsync(chip);
        Assert.True(chip.ShowPlainChip);
        Assert.False(chip.HoldsOriginalSource);
    }

    [AvaloniaFact]
    public async Task Remote_attachment_names_are_labels_not_local_paths()
    {
        using var dir = new TempDir();
        var local = Path.Combine(dir.Path, "secret.png");
        File.WriteAllBytes(local, TestImages.Png(300, 300));

        var turn = new UserTurnItem("see attached", null);
        turn.SyncFromRemote("see attached", [local, "//attacker.example/share/x.png", "notes.md"]);

        Assert.Equal(3, turn.Attachments.Count);
        foreach (var chip in turn.Attachments)
        {
            await WaitAsync(chip);
            Assert.False(chip.HasThumbnail);
            Assert.True(chip.ShowPlainChip);
            Assert.False(chip.HoldsOriginalSource);
        }
    }

    [AvaloniaFact]
    public async Task Remote_composer_thumbnail_comes_from_the_uploaded_bytes_not_from_the_remote_path()
    {
        using var dir = new TempDir();
        var local = Path.Combine(dir.Path, "decoy.png");
        File.WriteAllBytes(local, TestImages.Png(500, 500));
        var attachment = new AcpPromptAttachment { Kind = "image", Path = local, DisplayName = "图1" };

        var chip = AttachmentChipViewModel.RemovableImage(attachment, TestImages.Png(200, 100), _ => { });
        await WaitAsync(chip);

        Assert.Equal(new PixelSize(AttachmentChipViewModel.ThumbnailMaxSidePx, AttachmentChipViewModel.ThumbnailMaxSidePx / 2), chip.Thumbnail!.PixelSize);
        using var original = await chip.LoadOriginalAsync();
        Assert.Equal(new PixelSize(200, 100), Assert.IsType<Bitmap>(original!.Image).PixelSize);
    }

    [AvaloniaFact]
    public async Task Replayed_agent_picture_ignores_its_path_and_opens_from_the_private_cache()
    {
        using var dir = new TempDir();
        var decoy = Path.Combine(dir.Path, "decoy.png");
        File.WriteAllBytes(decoy, TestImages.Png(500, 500));
        var sentBytes = TestImages.Png(417, 233);
        var chip = AttachmentChipViewModel.ForSentMessage(new AcpPromptAttachment
        {
            Kind = "image",
            Path = decoy,
            DisplayName = "x.png",
            MimeType = "image/png",
            Base64Data = Convert.ToBase64String(sentBytes),
        });
        await WaitAsync(chip);

        Assert.True(chip.HasThumbnail);
        using var original = await chip.LoadOriginalAsync();
        Assert.Equal(new PixelSize(417, 233), Assert.IsType<Bitmap>(original!.Image).PixelSize);
        Assert.True(File.Exists(ParkedPath(sentBytes)), "an untrusted path is not a preview source: the picture is parked");
    }

    [AvaloniaFact]
    public async Task Picture_the_user_attached_reuses_its_file_instead_of_writing_a_copy()
    {
        using var dir = new TempDir();
        var bytes = TestImages.Png(389, 211);
        var path = Path.Combine(dir.Path, "mine.png");
        File.WriteAllBytes(path, bytes);
        var parked = ParkedPath(bytes);
        RemoveParkedCopy(parked);

        var chip = AttachmentChipViewModel.ForSentMessage(new AcpPromptAttachment
        {
            Kind = "image",
            Path = path,
            DisplayName = "mine.png",
            MimeType = "image/png",
            Base64Data = Convert.ToBase64String(bytes),
        }, trustLocalFile: true);
        await WaitAsync(chip);

        Assert.False(File.Exists(parked), "a trusted local file already is the preview source: nothing is written");
        using var original = await chip.LoadOriginalAsync();
        Assert.Equal(new PixelSize(389, 211), Assert.IsType<Bitmap>(original!.Image).PixelSize);

        // A file that no longer is the sent picture is not used for the preview: a copy is parked instead.
        File.WriteAllBytes(path, TestImages.Png(50, 50));
        var changed = AttachmentChipViewModel.ForSentMessage(new AcpPromptAttachment
        {
            Kind = "image",
            Path = path,
            DisplayName = "mine.png",
            MimeType = "image/png",
            Base64Data = Convert.ToBase64String(bytes),
        }, trustLocalFile: true);
        await WaitAsync(changed);
        Assert.True(File.Exists(parked));
    }

    [AvaloniaFact]
    public async Task Failed_decodes_release_the_sent_picture_data_on_every_path()
    {
        var garbage = AttachmentChipViewModel.ForSentMessage(new AcpPromptAttachment { Kind = "image", DisplayName = "bad", Base64Data = Convert.ToBase64String([1, 2, 3, 4, 5]) });
        var notBase64 = AttachmentChipViewModel.ForSentMessage(new AcpPromptAttachment { Kind = "image", DisplayName = "bad", Base64Data = "!!! not base64 !!!" });
        var good = AttachmentChipViewModel.ForSentMessage(Image(80, 80));
        foreach (var chip in new[] { garbage, notBase64, good }) await WaitAsync(chip);

        Assert.All(new[] { garbage, notBase64 }, chip =>
        {
            Assert.Null(chip.Attachment.Base64Data);
            Assert.False(chip.HoldsOriginalSource, "a failed decode must not leave the Base64 reachable from the chip");
            Assert.False(chip.CanPreview);
            Assert.True(chip.ShowPlainChip);
        });
        Assert.True(good.HoldsOriginalSource);
    }

    [AvaloniaFact]
    public async Task Sent_message_chip_drops_the_payload_but_keeps_thumbnail_and_preview()
    {
        var sent = Image(1200, 600, "图1");
        var chip = AttachmentChipViewModel.ForSentMessage(sent);

        // The stored attachment is lightweight: a long conversation does not hold every picture's Base64.
        Assert.Null(chip.Attachment.Base64Data);
        Assert.Equal("图1", chip.Attachment.DisplayName);
        Assert.Equal("image/png", chip.Attachment.MimeType);
        Assert.False(chip.CanRemove);

        await WaitAsync(chip);
        Assert.Equal(new PixelSize(AttachmentChipViewModel.ThumbnailMaxSidePx, 64), chip.Thumbnail!.PixelSize);

        // A pasted picture has no file of its own; clicking it still opens the original.
        using var original = await chip.LoadOriginalAsync();
        Assert.Equal(new PixelSize(1200, 600), Assert.IsType<Bitmap>(original!.Image).PixelSize);
    }

    [AvaloniaFact]
    public async Task User_turn_shows_image_thumbnails_and_plain_pills_side_by_side()
    {
        var turn = new UserTurnItem("look at these", [Image(900, 900, "图1"), new AcpPromptAttachment { Kind = "file", Path = "/w/a.cs", DisplayName = "a.cs" }]);
        Assert.Equal(2, turn.Attachments.Count);
        var picture = turn.Attachments[0];
        var file = turn.Attachments[1];
        await WaitAsync(picture);

        Assert.True(picture.HasThumbnail);
        Assert.Null(picture.Attachment.Base64Data);
        Assert.False(file.HasThumbnail);
        Assert.True(file.ShowPlainChip);
        Assert.Equal("a.cs", file.Label);
    }

    [AvaloniaFact]
    public async Task Non_image_attachment_with_inline_data_is_also_stripped_once_sent()
    {
        var chip = AttachmentChipViewModel.ForSentMessage(new AcpPromptAttachment { Kind = "audio", DisplayName = "clip.wav", Base64Data = "AAAA" });
        await WaitAsync(chip);
        Assert.Null(chip.Attachment.Base64Data);
        Assert.True(chip.ShowPlainChip);
    }

    [AvaloniaFact]
    public async Task Thumbnail_tooltip_names_the_file_first()
    {
        var chip = AttachmentChipViewModel.Removable(Image(64, 64, "图1"), _ => { });
        Assert.Equal("图1", chip.ThumbnailTooltip);
        var withPath = new AttachmentChipViewModel(new AcpPromptAttachment { Kind = "image", Path = "/w/pics/cat.png", DisplayName = "cat.png" });
        await WaitAsync(withPath);
        Assert.Equal("cat.png\n/w/pics/cat.png", withPath.ThumbnailTooltip);
    }

    [AvaloniaFact]
    public void Remove_button_calls_back_with_its_chip()
    {
        AttachmentChipViewModel? removed = null;
        var chip = AttachmentChipViewModel.Removable(Image(64, 64), c => removed = c);
        chip.RemoveChipCommand!.Execute(null);
        Assert.Same(chip, removed);
    }

    [AvaloniaFact]
    public async Task Thumbnail_card_shows_only_for_a_decoded_picture()
    {
        var picture = AttachmentChipViewModel.Removable(Image(300, 300), _ => { });
        var file = AttachmentChipViewModel.Removable(new AcpPromptAttachment { Kind = "file", Path = "/w/a.cs", DisplayName = "a.cs" }, _ => { });
        var pictureCard = new AttachmentThumbnailCard { DataContext = picture };
        var fileCard = new AttachmentThumbnailCard { DataContext = file };
        var window = new Window { Content = new StackPanel { Children = { pictureCard, fileCard } } };
        window.Show();
        try
        {
            var pictureBorder = Assert.IsType<Border>(pictureCard.FindControl<Border>("Card"));
            var fileBorder = Assert.IsType<Border>(fileCard.FindControl<Border>("Card"));
            Assert.False(pictureBorder.IsVisible, "hidden until the thumbnail is decoded");

            await WaitAsync(picture);
            Dispatcher.UIThread.RunJobs();

            Assert.True(pictureBorder.IsVisible);
            Assert.False(fileBorder.IsVisible);
            Assert.Equal(AttachmentThumbnailCard.CardSize, pictureBorder.Width);
            Assert.InRange(AttachmentThumbnailCard.CardSize, 48, 64);
            var image = pictureBorder.GetLogicalDescendants().OfType<Image>().Single();
            Assert.Same(picture.Thumbnail, image.Source);
        }
        finally
        {
            window.Close();
        }
    }

    private static string ParkedPath(byte[] bytes) =>
        Path.Combine(AttachmentPreviewFiles.DirectoryPath!, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) + ".png");

    private static void RemoveParkedCopy(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("octopus-chip-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    /// <summary>Waits for the background decode and lets the UI thread apply its result.</summary>
    private static async Task WaitAsync(AttachmentChipViewModel chip, int timeoutMs = 5000)
    {
        await chip.ThumbnailTask.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
        Dispatcher.UIThread.RunJobs();
    }
}
