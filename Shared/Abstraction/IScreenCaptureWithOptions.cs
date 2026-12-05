namespace AkerMcp.Shared.Abstraction
{
    /// <summary>
    /// Optional render/capture overrides passed to <see cref="IScreenCaptureWithOptions"/>.
    /// Engines apply only the fields they support for the duration of this single capture and restore scene settings afterwards.
    /// </summary>
    public sealed class ScreenCaptureOptions
    {
        public string ViewType { get; set; } = "game";
        public string? FocusObject { get; set; }
        public int? Width { get; set; }
        public int? Height { get; set; }
        public int? Samples { get; set; }
        public string? RenderEngine { get; set; }
        public string? ViewTransform { get; set; }
        public string? Camera { get; set; }
        public bool? Transparent { get; set; }
        public bool? FullResolution { get; set; }

        public bool HasOverrides =>
            !string.IsNullOrWhiteSpace(FocusObject)
            || Width.HasValue
            || Height.HasValue
            || Samples.HasValue
            || !string.IsNullOrWhiteSpace(RenderEngine)
            || !string.IsNullOrWhiteSpace(ViewTransform)
            || !string.IsNullOrWhiteSpace(Camera)
            || Transparent.HasValue
            || FullResolution == true;
    }

    /// <summary>
    /// Optional extension of <see cref="IScreenCapture"/> for engines that support per-capture render settings
    /// (resolution, samples, view transform, render engine, explicit camera, transparency, or framing an object).
    /// </summary>
    public interface IScreenCaptureWithOptions
    {
        (byte[] bytes, string contentType)? CaptureView(ScreenCaptureOptions options);
    }
}
