// GpuUploader.cs
// Gives the animation overlay a real graphics-card texture (Direct3D 11) instead of handing SteamVR a block of
// memory every frame, which made SteamVR stall at high frame rates. Uses the Vortice.Direct3D11 package.
// If anything here fails, the animation falls back to the old memory method at a lower rate.

#nullable enable

using System;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace TargetCalibrator;

internal sealed class GpuUploader : IDisposable
{
    private readonly int _size;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private ID3D11Texture2D? _texture;

    private GpuUploader(int size) { _size = size; }

    /// <summary>Makes the device and the texture. Returns null (and a reason) if that is not possible.</summary>
    public static GpuUploader? TryCreate(int size, out string? why)
    {
        why = null;
        var up = new GpuUploader(size);
        try
        {
            var result = D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_0 },
                out ID3D11Device? device,
                out FeatureLevel _,
                out ID3D11DeviceContext? context);
            if (result.Failure || device == null || context == null)
            {
                why = "D3D11CreateDevice failed: " + result;
                up.Dispose();
                return null;
            }
            up._device = device;
            up._context = context;

            var desc = new Texture2DDescription
            {
                Width = size,
                Height = size,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R8G8B8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None,
            };
            up._texture = device.CreateTexture2D(desc);
            return up;
        }
        catch (Exception ex)
        {
            why = ex.GetType().Name + ": " + ex.Message;
            up.Dispose();
            return null;
        }
    }

    /// <summary>Copies size x size RGBA bytes into the texture and hands the texture to the overlay.</summary>
    public string? Upload(ulong overlayHandle, IntPtr rgbaBytes)
    {
        if (_context == null || _texture == null) return "no texture";
        _context.UpdateSubresource(_texture, 0, null, rgbaBytes, _size * 4, 0);
        _context.Flush();

        Valve.VR.CVROverlay? ov = Valve.VR.OpenVR.Overlay;
        if (ov == null) return "no overlay interface";
        var tex = new Valve.VR.Texture_t
        {
            handle = _texture.NativePointer,
            eType = Valve.VR.ETextureType.DirectX,
            eColorSpace = Valve.VR.EColorSpace.Auto,
        };
        Valve.VR.EVROverlayError e = ov.SetOverlayTexture(overlayHandle, ref tex);
        return e == Valve.VR.EVROverlayError.None ? null : "SetOverlayTexture: " + e;
    }

    public void Dispose()
    {
        _texture?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
        _texture = null;
        _context = null;
        _device = null;
    }
}
