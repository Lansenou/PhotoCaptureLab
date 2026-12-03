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
        /// thread. remaining, if set, gets the seconds left in the current countdown every frame,
        /// for a UI countdown. Cancellation throws OperationCanceledException.
        /// </summary>
        public static async Task<bool> WaitUntilSteadyAsync(Transform head, TimeSpan steadyFor, float maxDegrees, float maxMeters,
            TimeSpan giveUpAfter, CancellationToken cancellationToken = default, Action<float> remaining = null)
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
                var left = (float)steadyFor.TotalSeconds - (now - anchorTime);
                remaining?.Invoke(Mathf.Max(0f, left));
                if (left <= 0f)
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
