using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace PhotoCaptureLab
{
    /// <summary>Waits for a head (or any Transform) to hold still, for ResilientPhotoCapture.Settle.</summary>
    public static class HeadSteadiness
    {
        /// <summary>
        /// Completes true once head has stayed within maxDegrees and maxMeters of one pose for
        /// steadyFor. Moving past either limit restarts the countdown from the new pose. Completes
        /// false when giveUpAfter passes first. Polls once per frame, so call it from Unity's main
        /// thread. progress, if set, gets 0..1 every frame: the share of steadyFor held so far,
        /// back to 0 when the head moves, 1 just before returning true. Use it for a loader bar
        /// (slider.value = p) or a countdown ((1 - p) * steadyFor). Cancellation throws
        /// OperationCanceledException.
        /// </summary>
        public static async Task<bool> WaitUntilSteadyAsync(Transform head, TimeSpan steadyFor, float maxDegrees, float maxMeters,
            TimeSpan giveUpAfter, CancellationToken cancellationToken = default, Action<float> progress = null)
        {
            if (head == null)
            {
                throw new ArgumentNullException(nameof(head));
            }
            var begin = Time.realtimeSinceStartup;
            var anchorTime = begin;
            var anchorPosition = head.position;
            var anchorRotation = head.rotation;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var now = Time.realtimeSinceStartup;
                if (Quaternion.Angle(anchorRotation, head.rotation) > maxDegrees || Vector3.Distance(anchorPosition, head.position) > maxMeters)
                {
                    anchorTime = now;
                    anchorPosition = head.position;
                    anchorRotation = head.rotation;
                }
                var held = steadyFor > TimeSpan.Zero ? Mathf.Clamp01((now - anchorTime) / (float)steadyFor.TotalSeconds) : 1f;
                progress?.Invoke(held);
                if (held >= 1f)
                {
                    return true;
                }
                if (now - begin >= giveUpAfter.TotalSeconds)
                {
                    return false;
                }
                // Under UnitySynchronizationContext this resumes on the main thread next frame.
                await Task.Yield();
            }
        }
    }
}
