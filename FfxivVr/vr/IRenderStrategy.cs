using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Silk.NET.Maths;
using Silk.NET.OpenXR;
using System.Threading.Tasks;

namespace FfxivVR;

public unsafe interface IRenderStrategy
{
    public VRSessionData? VRSessionData { get; }

    void Initialize(Vector2D<uint> size);
    void UpdateCamera(Camera* camera);
    void PrepareCameraPhase(View[] view, VRInputData inputData, VRCameraMode cameraType, Task<FrameState> waitFrameTask);
    void OnStartUI();
    void OnStartUIRender(Eye? eye);
    bool ShouldSecondRender();
    bool OnPresentFrame();
    void ExecuteCommands(ImmediateContext* context, int commandListId, System.Action executeOriginal);
    void OnSessionEnd();
}