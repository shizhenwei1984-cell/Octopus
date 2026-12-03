using Avalonia.Controls;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Terminals;
using PhotosUI;

namespace Octopus.Mobile.iOS;

/// <summary>
/// The system photo picker on iOS. Avalonia's storage picker still uses <c>UIImagePickerController</c>, whose image URL
/// is not reliable and whose delegate must close the picker itself; <see cref="PHPickerViewController"/> is the picker
/// Apple provides for the photo library since iOS 14 and needs no photo-library permission prompt.
/// </summary>
internal static class IosImagePicker
{
    private static readonly Lock Gate = new();
    private static PickerDelegate? s_activeDelegate;

    public static Task<PickedImage?> PickAsync(TopLevel? topLevel)
    {
        var tcs = new TaskCompletionSource<PickedImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            try
            {
                var presenter = FindTopViewController();
                if (presenter is null)
                {
                    tcs.TrySetResult(null);
                    return;
                }

                var configuration = new PHPickerConfiguration
                {
                    Filter = PHPickerFilter.ImagesFilter,
                    SelectionLimit = 1,
                    PreferredAssetRepresentationMode = PHPickerConfigurationAssetRepresentationMode.Current,
                };
                var picker = new PHPickerViewController(configuration);
                var pickerDelegate = new PickerDelegate(tcs);
                lock (Gate)
                {
                    if (s_activeDelegate is not null)
                    {
                        tcs.TrySetResult(null);
                        return;
                    }
                    s_activeDelegate = pickerDelegate;
                }

                picker.Delegate = pickerDelegate;
                presenter.PresentViewController(picker, animated: true, completionHandler: null);
                if (picker.PresentationController is { } presentationController)
                    presentationController.Delegate = pickerDelegate.DismissalDelegate;
            }
            catch (Exception e)
            {
                MobileDiagnostics.Error("IMAGE", "iOS photo picker could not open", e);
                tcs.TrySetException(new IOException("The photo picker could not open.", e));
            }
        });
        return tcs.Task;
    }

    private static void ClearActive(PickerDelegate pickerDelegate)
    {
        lock (Gate)
        {
            if (ReferenceEquals(s_activeDelegate, pickerDelegate)) s_activeDelegate = null;
        }
    }

    private static async Task<PickedImage?> ReadAsync(PHPickerResult result)
    {
        var provider = result.ItemProvider;
        var loaded = await LoadAsync(provider).ConfigureAwait(false);
        if (loaded is not { } choice) return null;
        var (type, data) = choice;
        using (data)
        {
            if ((long)data.Length > ImagePicking.MaxReadBytes) throw new ImageTooLargeException();

            var bytes = data.ToArray();
            var name = NameWithExtension(provider.SuggestedName, type);
            if (GoesAsItIs(type)) return new PickedImage(name, bytes);

            // A camera photo is commonly HEIC. UIKit reads it and writes a JPEG with its orientation in EXIF; the shared
            // upload code then turns it upright and scales it like a picture picked anywhere else.
            var jpeg = AsJpeg(bytes);
            return jpeg is null
                ? new PickedImage(name, bytes)
                : new PickedImage(Path.ChangeExtension(name, ".jpg"), jpeg);
        }
    }

    /// <summary>Loads the first representation the picker can actually produce; an HDR HEIC often also lists JPEG, but one of them can fail.</summary>
    private static async Task<(string Type, NSData Data)?> LoadAsync(NSItemProvider provider)
    {
        Exception? error = null;
        var identifiers = provider.RegisteredTypeIdentifiers.Distinct().ToArray();
        var imageTypes = identifiers.Where(IsImageType).ToArray();
        foreach (var type in imageTypes.Length > 0 ? imageTypes : identifiers)
        {
            try
            {
                var data = await provider.LoadDataRepresentationAsync(type).ConfigureAwait(false);
                if (data is not null && data.Length > 0) return (type, data);
            }
            catch (Exception e)
            {
                error = e;
            }
        }
        if (error is not null) throw new IOException("The chosen picture could not be read.", error);
        return null;
    }

    private static bool IsImageType(string type)
    {
        using var uniformType = UniformTypeIdentifiers.UTType.CreateFromIdentifier(type);
        return uniformType?.ConformsTo(UniformTypeIdentifiers.UTTypes.Image) == true;
    }

    /// <summary>The types the shared upload code and the host already understand byte for byte.</summary>
    private static bool GoesAsItIs(string type) => type is "public.png" or "public.jpeg" or "com.compuserve.gif" or "org.webmproject.webp" or "org.webpproject.webp";

    private static byte[]? AsJpeg(byte[] bytes)
    {
        try
        {
            using var input = NSData.FromArray(bytes);
            using var image = UIImage.LoadFromData(input, 1);
            if (image is null) return null;
            using var output = image.AsJPEG((System.Runtime.InteropServices.NFloat)0.95);
            return output?.ToArray();
        }
        catch (Exception e)
        {
            MobileDiagnostics.Error("IMAGE", "iOS photo conversion to JPEG failed", e);
            return null;
        }
    }

    private static string NameWithExtension(string? suggestedName, string type)
    {
        var file = Path.GetFileName(suggestedName ?? "");
        if (file.Length == 0) file = "picture";
        var extension = Extension(type);
        if (extension is not null && !Path.GetExtension(file).Equals(extension, StringComparison.OrdinalIgnoreCase))
            file = Path.ChangeExtension(file, extension);
        if (Path.GetExtension(file).Length == 0) file += extension ?? ".image";
        return file;
    }

    private static string? Extension(string type) => type switch
    {
        "public.png" => ".png",
        "public.jpeg" => ".jpg",
        "com.compuserve.gif" => ".gif",
        "org.webmproject.webp" or "org.webpproject.webp" => ".webp",
        "public.heic" => ".heic",
        "public.heif" => ".heif",
        "public.tiff" => ".tiff",
        "com.microsoft.bmp" => ".bmp",
        _ => null,
    };

    private static UIViewController? FindTopViewController()
    {
        UIWindow? window = null;
        foreach (var scene in UIApplication.SharedApplication.ConnectedScenes)
        {
            if (scene is UIWindowScene windowScene && windowScene.ActivationState == UISceneActivationState.ForegroundActive)
            {
                window = windowScene.Windows.FirstOrDefault(w => w.IsKeyWindow) ?? windowScene.Windows.FirstOrDefault();
                if (window is not null) break;
            }
        }
        var current = window?.RootViewController;
        while (current?.PresentedViewController is { } presented)
        {
            current = presented;
        }
        return current;
    }

    private sealed class PickerDelegate : PHPickerViewControllerDelegate
    {
        private const int Waiting = 0;
        private const int Done = 1;
        private const int Reading = 2;

        private readonly TaskCompletionSource<PickedImage?> _tcs;
        private int _state;

        public PickerDelegate(TaskCompletionSource<PickedImage?> tcs)
        {
            _tcs = tcs;
            DismissalDelegate = new PresentationDismissalDelegate(Cancel);
        }

        public IUIAdaptivePresentationControllerDelegate DismissalDelegate { get; }

        public override void DidFinishPicking(PHPickerViewController picker, PHPickerResult[] results)
        {
            try
            {
                var result = results.FirstOrDefault();
                if (result is null)
                {
                    picker.DismissViewController(animated: true, completionHandler: null);
                    Cancel();
                    return;
                }

                // The programmatic close after a selection also raises DidDismiss; Reading tells it apart from a swipe-away cancellation.
                if (Interlocked.CompareExchange(ref _state, Reading, Waiting) != Waiting)
                {
                    picker.DismissViewController(animated: true, completionHandler: null);
                    return;
                }

                picker.DismissViewController(animated: true, completionHandler: null);
                ClearActive(this);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        Complete(await ReadAsync(result).ConfigureAwait(false));
                    }
                    catch (Exception e) when (e is ImageTooLargeException or InvalidDataException or IOException)
                    {
                        Fail(e);
                    }
                    catch (Exception e)
                    {
                        MobileDiagnostics.Error("IMAGE", "iOS picked photo could not be read", e);
                        Fail(new IOException("The chosen picture could not be read.", e));
                    }
                });
            }
            catch (Exception e)
            {
                MobileDiagnostics.Error("IMAGE", "iOS photo picker completion failed", e);
                Cancel();
            }
        }

        private void Cancel()
        {
            ClearActive(this);
            if (Interlocked.CompareExchange(ref _state, Done, Waiting) == Waiting) _tcs.TrySetResult(null);
        }

        private void Complete(PickedImage? image)
        {
            if (Interlocked.CompareExchange(ref _state, Done, Reading) == Reading) _tcs.TrySetResult(image);
        }

        private void Fail(Exception error)
        {
            if (Interlocked.CompareExchange(ref _state, Done, Reading) == Reading) _tcs.TrySetException(error);
        }
    }

    private sealed class PresentationDismissalDelegate(Action dismissed) : UIAdaptivePresentationControllerDelegate
    {
        public override void DidDismiss(UIPresentationController presentationController) => dismissed();
    }
}
