# PhotoCaptureLab

A resilient wrapper for `UnityEngine.Windows.WebCam.PhotoCapture` on Windows and
HoloLens:

- it times out lost callbacks;
- it repairs the native state a failed capture leaves behind;
- it retries while another app or a Mixed Reality Capture stream holds the camera;
- one async call returns the outcome, the frame and the texture.

```csharp
using PhotoCaptureLab;

var capture = new ResilientPhotoCapture();
capture.StatusTextChanged += text => statusText.text = text;
using (var result = await capture.CaptureAsync())
{
    if (result.Captured)
    {
        rawImage.texture = result.Texture;
    }
}
```

The repository README covers install, usage, the root cause and the test
harness: https://github.com/Lansenou/PhotoCaptureLab#readme
