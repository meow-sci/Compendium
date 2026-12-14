using Brutal.Numerics;
using KSA;

namespace Compendium
{
    internal static class AerobrakeAxisRenderer
    {
        internal static bool ShowSelectedAxis;

        internal static void Draw(Vehicle vehicle, IViewport viewport, Vehicle? selectedVehicle, int[] directions)
        {
            if (!ShowSelectedAxis || !ReferenceEquals(vehicle, selectedVehicle) || vehicle.IsDisposed)
                return;

            int axisIndex = Array.FindIndex(directions, direction => direction != 0);
            if (axisIndex < 0 || !(vehicle.MeanRadius > 0)) return;

            float length = (float)(vehicle.MeanRadius * 1.5);
            Camera camera = viewport.GetCamera();
            float3 origin = float3.Pack(camera.GetPositionEgo(vehicle));
            floatQuat rotation = floatQuat.Pack(vehicle.Body2Cce);
            float3 axis = float3.Transform(float3.Pack(Compendium.GetAerobrakeAxisVector(axisIndex, directions[axisIndex])), rotation);
            float3 wing1 = float3.Transform(float3.Pack(Compendium.GetAerobrakeAxisVector((axisIndex + 1) % 3, 1)), rotation);
            float3 wing2 = float3.Transform(float3.Pack(Compendium.GetAerobrakeAxisVector((axisIndex + 2) % 3, 1)), rotation);
            byte4 color = axisIndex switch
            {
                0 => Color.Red,
                1 => Color.Green,
                _ => Color.Blue,
            };
            float3 tip = origin + axis * length;
            float3 wingBase = tip - axis * (length * (0.25f / 3f));

            DrawLine(origin, tip);
            DrawWings(wing1);
            DrawWings(wing2);

            void DrawWings(float3 wing)
            {
                DrawLine(wingBase + wing * (length * 0.04f), tip);
                DrawLine(tip, wingBase - wing * (length * 0.04f));
            }

            void DrawLine(float3 start, float3 end)
            {
                if (!TryGetParallelLineOffsets(camera, start, end, out float3 startOffset, out float3 endOffset))
                {
                    AddLine(start, end);
                    return;
                }

                AddLine(start - startOffset, end - endOffset);
                AddLine(start + startOffset, end + endOffset);
            }

            void AddLine(float3 start, float3 end)
            {
                OrbitLinePass.AddLineVertex(viewport, start, color);
                OrbitLinePass.AddLineVertex(viewport, end, color);
                OrbitLinePass.AddLineEnd(viewport);
            }
        }

        private static bool TryGetParallelLineOffsets(Camera camera, float3 start, float3 end, out float3 startOffset, out float3 endOffset)
        {
            startOffset = endOffset = float3.Zero;
            double4 startClip = camera.EgoToClipDouble(double3.Unpack(start));
            double4 endClip = camera.EgoToClipDouble(double3.Unpack(end));
            if (!(startClip.W > 0) || !(endClip.W > 0) || !(camera.ScreenSize.X > 0) || !(camera.ScreenSize.Y > 0))
                return false;

            double3 startNdc = Camera.ClipToNdc(startClip);
            double3 endNdc = Camera.ClipToNdc(endClip);
            double dx = (endNdc.X - startNdc.X) * camera.ScreenSize.X;
            double dy = (endNdc.Y - startNdc.Y) * camera.ScreenSize.Y;
            double magnitude = Math.Sqrt(dx * dx + dy * dy);
            if (!(magnitude > 1e-8) || !double.IsFinite(magnitude)) return false;

            // Each one-pixel line is displaced half a pixel to either side in screen space.
            double3 offsetNdc = new double3(-dy / magnitude / camera.ScreenSize.X, dx / magnitude / camera.ScreenSize.Y, 0);
            double3 startEgo = camera.NdcToEgo(startNdc);
            double3 endEgo = camera.NdcToEgo(endNdc);
            double3 startDelta = camera.NdcToEgo(startNdc + offsetNdc) - startEgo;
            double3 endDelta = camera.NdcToEgo(endNdc + offsetNdc) - endEgo;
            if (!double.IsFinite(startDelta.X) || !double.IsFinite(startDelta.Y) || !double.IsFinite(startDelta.Z)
                || !double.IsFinite(endDelta.X) || !double.IsFinite(endDelta.Y) || !double.IsFinite(endDelta.Z))
                return false;
            startOffset = float3.Pack(startDelta);
            endOffset = float3.Pack(endDelta);
            return true;
        }
    }
}
