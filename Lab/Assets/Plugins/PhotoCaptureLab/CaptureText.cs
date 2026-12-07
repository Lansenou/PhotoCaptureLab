namespace PhotoCaptureLab
{
    /// <summary>
    /// Short user-facing English text for capture stages and results, for a status label:
    /// capture.StageChanged += stage => statusText.text = stage.ToDisplayText();
    /// For other languages or wording, switch on the enums yourself.
    /// </summary>
    public static class CaptureText
    {
        public static string ToDisplayText(this CaptureStage stage)
        {
            switch (stage)
            {
                case CaptureStage.WaitingForPreviousCapture: return "Waiting for the previous photo...";
                case CaptureStage.CheckingNativeState: return "Checking the camera...";
                case CaptureStage.CheckingCameraUsage: return "Checking whether another app is using the camera...";
                case CaptureStage.WaitingForMixedRealityCapture: return "Waiting for the mixed reality recording or stream to stop...";
                case CaptureStage.WaitingToRetry: return "A mixed reality stream started. Trying again...";
                case CaptureStage.Creating: return "Opening the camera...";
                case CaptureStage.StartingPhotoMode: return "Starting the camera...";
                case CaptureStage.Settling: return "Hold still...";
                case CaptureStage.TakingPhoto: return "Taking the photo...";
                case CaptureStage.StoppingPhotoMode: return "Stopping the camera...";
                case CaptureStage.Disposing: return "Closing the camera...";
                case CaptureStage.RepairingNativeState: return "Resetting the camera after an earlier failure...";
                case CaptureStage.Done: return "Done";
                default: return stage.ToString();
            }
        }

        public static string ToDisplayText(this CaptureStatus status)
        {
            switch (status)
            {
                case CaptureStatus.Captured: return "Photo taken";
                case CaptureStatus.NoCamera: return "No camera found";
                case CaptureStatus.CameraUnavailable: return "The camera is busy. Try again in a moment.";
                case CaptureStatus.Timeout: return "The camera did not respond. Try again.";
                case CaptureStatus.Canceled: return "Photo canceled";
                case CaptureStatus.SubsystemPoisoned: return "The camera is stuck. Restart the app.";
                case CaptureStatus.NotSteady: return "Hold still and try again";
                case CaptureStatus.Interrupted: return "A mixed reality recording or stream took the camera. Try again.";
                default: return status.ToString();
            }
        }

        /// <summary>The status text, naming the other apps when Windows reported them using the camera.</summary>
        public static string ToDisplayText(this CaptureOutcome outcome)
        {
            if ((outcome.Status == CaptureStatus.CameraUnavailable || outcome.Status == CaptureStatus.Timeout) && outcome.OtherCameraApps != null)
            {
                return $"The camera is in use by {outcome.OtherCameraApps}. Close it and try again.";
            }
            if (outcome.Status == CaptureStatus.CameraUnavailable && outcome.Detail == "Mixed Reality Capture is recording")
            {
                return "A mixed reality recording or stream is using the camera. Stop it and try again.";
            }
            return outcome.Status.ToDisplayText();
        }
    }
}
