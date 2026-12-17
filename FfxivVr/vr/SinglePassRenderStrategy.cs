using Dalamud.Plugin;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Silk.NET.Direct3D11;
using Silk.NET.Maths;
using Silk.NET.OpenXR;
using System;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;

namespace FfxivVR;

public unsafe class SinglePassRenderStrategy(
    RenderPipelineInjector renderPipelineInjector,
    Renderer renderer,
    Logger logger,
    FramePrediction framePrediction,
    InputManager inputManager,
    VRCamera vrCamera,
    FfxivVrNative ffxivVrNative,
    DxDeviceContext dxDeviceContext,
    Configuration configuration,
    IDalamudPluginInterface pluginInterface
) : IRenderStrategy, IDisposable
{
    public VRSessionData? VRSessionData { get; private set; }
    public VRSessionData? RenderSessionData { get; private set; }

    private FrameState? renderFrameState = null;
    private Task<FrameState>? waitFrameTask = null;
    private Vector2D<uint>? pendingNativeSize;
    private nint lastCompositingTexture;
    private nint lastGeometryTexture;
    private nint lastGBufferTexture;

    public void Initialize(Vector2D<uint> size)
    {
        logger.Debug($"Configure VR with size {size}");
        if (NativeLogDirectory() is string logDirectory)
        {
            logger.Info($"Debug log: {Path.Combine(logDirectory, "ffxiv_vr_native.log")}");
        }
        pendingNativeSize = size;
    }

    public void Dispose()
    {
        ffxivVrNative.Dispose();
    }

    private void EnsureNativeInitialized()
    {
        if (pendingNativeSize is not Vector2D<uint> size)
        {
            return;
        }
        var compositingTexture = GameTextures.GetCompositingTexture();
        var geometryTexture = GameTextures.GetGeometryTexture();
        var gBufferTexture = GameTextures.GetGBufferTexture();
        if (compositingTexture == null || geometryTexture == null || gBufferTexture == null)
        {
            return;
        }
        if (compositingTexture->ActualWidth != size.X || compositingTexture->ActualHeight != size.Y)
        {
            return;
        }
        if (geometryTexture->ActualWidth != size.X || geometryTexture->ActualHeight != size.Y)
        {
            return;
        }
        var compositingPtr = (nint)compositingTexture->D3D11Texture2D;
        var geometryPtr = (nint)geometryTexture->D3D11Texture2D;
        var gBufferPtr = (nint)gBufferTexture->D3D11Texture2D;
        if (ffxivVrNative.Initialized)
        {
            if (compositingPtr == lastCompositingTexture && geometryPtr == lastGeometryTexture && gBufferPtr == lastGBufferTexture)
            {
                return;
            }
            logger.Debug("Compositing/geometry render targets were reallocated, reinitializing native render");
            ffxivVrNative.Shutdown();
        }
        logger.Debug($"Compositing/geometry textures resized to {size}, initializing native render");
        if (ffxivVrNative.Initialize(dxDeviceContext, size, compositingTexture->D3D11Texture2D, geometryTexture->D3D11Texture2D, gBufferTexture->D3D11Texture2D, NativeLogDirectory()))
        {
            lastCompositingTexture = compositingPtr;
            lastGeometryTexture = geometryPtr;
            lastGBufferTexture = gBufferPtr;
        }
    }

    private string? NativeLogDirectory()
    {
        if (!configuration.EnableDebug)
        {
            return null;
        }
        return pluginInterface.ConfigDirectory.FullName;
    }

    public void PrepareCameraPhase(View[] views, VRInputData inputData, VRCameraMode cameraType, Task<FrameState> waitFrameTask)
    {
        this.waitFrameTask = waitFrameTask;
        VRSessionData = new VRSessionData(views, inputData, cameraType);
    }

    private void SetEyeProjections(View[] views)
    {
        var centerView = vrCamera.ComputeCenterView(views[Eye.Left.ToIndex()], views[Eye.Right.ToIndex()]);
        SetEyeProjection(Eye.Left, centerView, views[Eye.Left.ToIndex()]);
        SetEyeProjection(Eye.Right, centerView, views[Eye.Right.ToIndex()]);
    }

    private void SetEyeProjection(Eye eye, View centerView, View eyeView)
    {
        var deltaView = vrCamera.ComputeEyeDeltaView(centerView, eyeView);
        var projection = Matrix4x4.Transpose(vrCamera.ComputeGameProjectionMatrix(eyeView));
        ffxivVrNative.SetProjectionMatrix(eye, (float*)&deltaView, (float*)&projection);
    }
    public void UpdateCamera(Camera* camera)
    {
        if (VRSessionData is VRSessionData phase)
        {
            var centerView = vrCamera.ComputeCenterView(phase.Views[Eye.Left.ToIndex()], phase.Views[Eye.Right.ToIndex()]);
            if (pendingNativeSize is Vector2D<uint> size && size.X > 0 && size.Y > 0)
            {
                centerView.Fov = VRCamera.WidenFovToAspect(centerView.Fov, (float)size.X / size.Y);
            }
            if (!phase.CameraMode.UseHeadMovement)
            {
                var headCenter = (phase.Views[Eye.Left.ToIndex()].Pose.Position.ToVector3D() + phase.Views[Eye.Right.ToIndex()].Pose.Position.ToVector3D()) / 2;
                centerView.Pose.Position = (centerView.Pose.Position.ToVector3D() - headCenter).ToVector3f();
            }
            vrCamera.UpdateCamera(camera, phase.GetGameCamera(vrCamera.CreateGameCamera), phase.CameraMode, centerView);
        }
    }


    public void OnStartUI()
    {
        renderPipelineInjector.QueueEyeMarkerCommand(Eye.Left);
        renderPipelineInjector.QueueClearCommand();
    }


    Eye eye = Eye.Left;
    public void OnStartUIRender(Eye? _eye)
    {
        if (_eye == null)
        {
        }
        else
        {
            var texture = GameTextures.GetCompositingTexture();
            var depth = GameTextures.GetGameDepthTexture();
            renderer.CopyTexture(eye, (ID3D11Texture2D*)texture->D3D11Texture2D, (ID3D11Texture2D*)depth->D3D11Texture2D);
            if (eye == Eye.Left)
            {
                eye = Eye.Right;
            }
            else
            {
                eye = Eye.Left;
            }
        }
    }

    public bool ShouldSecondRender()
    {
        return false;
    }

    private const int RootCommandListId = 30;

    public void ExecuteCommands(ImmediateContext* context, int commandListId, System.Action executeOriginal)
    {
        if (commandListId != RootCommandListId)
        {
            executeOriginal();
            return;
        }
        if (RenderSessionData is VRSessionData render)
        {
            SetEyeProjections(render.Views);
            ffxivVrNative.SetNameplateAnchors(render.NameplateAnchors);
        }
        ExecuteCommandsForEye(context, Eye.Left, executeOriginal);
        logger.Trace("ExecuteCommands replaying top-level call a second time");
        ExecuteCommandsForEye(context, Eye.Right, executeOriginal);
    }

    private void ExecuteCommandsForEye(ImmediateContext* context, Eye eye, System.Action executeOriginal)
    {
        ffxivVrNative.SetActiveEye(eye);
        ImmediateContextExtended.FromImmediateContext(context)->InvalidateConstantBuffers();
        executeOriginal();
        ffxivVrNative.SetActiveEye(null);
    }

    public bool OnPresentFrame()
    {
        if (RenderSessionData is VRSessionData render && renderFrameState is FrameState frameState)
        {
            logger.Trace("Wait for VR frame sync");
            renderer.StartFrame();
            renderFrameState = null;
            if (frameState.ShouldRender == 1)
            {
                ffxivVrNative.SetRenderHooksEnabled(false);
                var leftLayer = renderer.RenderEye(new EyeRender(Eye.Left, render.Views[Eye.Left.ToIndex()]), inputManager.GetAimLine(AimType.Head, render.VRInputData));
                var rightLayer = renderer.RenderEye(new EyeRender(Eye.Right, render.Views[Eye.Right.ToIndex()]), inputManager.GetAimLine(AimType.Head, render.VRInputData));
                ffxivVrNative.SetRenderHooksEnabled(true);
                renderer.EndFrame(frameState, render.Views, [leftLayer, rightLayer]);
            }
            else
            {
                logger.Trace("Frame skipped");
                renderer.SkipFrame(frameState);
            }
            RenderSessionData = null;
        }
        ffxivVrNative.SetRenderHooksEnabled(false);
        renderer.RenderWindow(Eye.Left);
        ffxivVrNative.SetRenderHooksEnabled(true);
        if (VRSessionData is VRSessionData phase && waitFrameTask is Task<FrameState> task)
        {
            VRSessionData = null;
            waitFrameTask = null;
            var nextFrameState = task.Result;
            framePrediction.MarkPredictedFrameTime(nextFrameState.PredictedDisplayTime);
            if (nextFrameState.ShouldRender == 1)
            {
                renderFrameState = nextFrameState;
                RenderSessionData = phase;
            }
            else
            {
                renderFrameState = null;
                renderer.StartFrame();
                renderer.SkipFrame(nextFrameState);
            }
        }
        EnsureNativeInitialized();
        return true;
    }

    public void OnSessionEnd()
    {
        // Ensure we end the frame if we need to end the session
        VRSessionData = null;
        if (renderFrameState is FrameState fs)
        {
            renderer.StartFrame();
            renderFrameState = null;
            renderer.SkipFrame(fs);
        }
        RenderSessionData = null;
        if (waitFrameTask is Task<FrameState> task)
        {
            waitFrameTask = null;
            renderer.SkipWaitedFrame(task);
        }
        framePrediction.Reset();
    }
}