using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Silk.NET.Direct3D11;
using Silk.NET.Maths;
using Silk.NET.OpenXR;
using System.Threading.Tasks;

namespace FfxivVR;

public unsafe class AltEyeRenderStrategy(
    Renderer renderer,
    FramePrediction framePrediction,
    Logger logger,
    InputManager inputManager,
    RenderPipelineInjector renderPipelineInjector,
    VRCamera vrCamera
) : IRenderStrategy
{
    public VRSessionData? VRSessionData { get; private set; }
    private Eye eye;
    private Task<FrameState>? waitFrameTask;
    private RenderPhase? renderPhase = null;

    public void Initialize(Vector2D<uint> size)
    {
    }

    public void UpdateCamera(Camera* camera)
    {
        if (VRSessionData is VRSessionData phase)
        {
            logger.Trace($"Set {eye} camera matrix");
            var view = CurrentView(phase, phase.CameraMode.UseHeadMovement);
            vrCamera.UpdateCamera(camera, phase.GetGameCamera(vrCamera.CreateGameCamera), phase.CameraMode, view);
        }
    }

    private View CurrentView(VRSessionData phase, bool includeHeadMovement)
    {
        if (includeHeadMovement)
        {
            return phase.Views[eye.ToIndex()];
        }
        else
        {
            var view = phase.Views[eye.ToIndex()];
            var center = (phase.Views[0].Pose.Position.ToVector3D() + phase.Views[1].Pose.Position.ToVector3D()) / 2;
            view.Pose.Position = (view.Pose.Position.ToVector3D() - center).ToVector3f();
            return view;
        }
    }

    public void PrepareCameraPhase(View[] views, VRInputData inputData, VRCameraMode cameraType, Task<FrameState> waitFrameTask)
    {
        eye = Eye.Left;
        this.waitFrameTask = waitFrameTask;
        VRSessionData = new VRSessionData(views, inputData, cameraType);
    }

    public void OnStartUI()
    {
        if (VRSessionData != null)
        {
            logger.Trace($"Queue {eye} render");
            renderPipelineInjector.QueueEyeMarkerCommand(eye);
            // Only clear the left view to get a clean render for copying
            // The right view we skip clearing which lets it display the VR view
            if (eye == Eye.Left)
            {
                renderPipelineInjector.QueueClearCommand();
            }
        }
    }

    public void OnStartUIRender(Eye? eye)
    {
        if (eye is { } e)
        {
            var texture = GameTextures.GetCompositingTexture();
            var depth = GameTextures.GetGameDepthTexture();
            renderer.CopyTexture(e, (ID3D11Texture2D*)texture->D3D11Texture2D, (ID3D11Texture2D*)depth->D3D11Texture2D);
        }
    }

    public bool ShouldSecondRender()
    {
        return VRSessionData != null && eye == Eye.Right;
    }

    public void ExecuteCommands(ImmediateContext* context, int commandListId, System.Action executeOriginal)
    {
        executeOriginal();
    }

    public bool OnPresentFrame()
    {
        var shouldPresent = true;
        if (renderPhase is LeftRenderPhase leftRenderPhase)
        {
            logger.Trace("Wait for VR frame sync");
            var frameState = leftRenderPhase.WaitFrame();
            framePrediction.MarkPredictedFrameTime(frameState.PredictedDisplayTime);
            renderer.StartFrame();
            renderPhase = null;
            // Skip presenting the left view to avoid flicker when displaying the right view
            shouldPresent = false;
            if (frameState.ShouldRender == 1)
            {
                logger.Trace("Render left eye");
                var leftLayer = renderer.RenderEye(leftRenderPhase.CreateEyeRender(), inputManager.GetAimLine(AimType.Head, leftRenderPhase.VRInputData));
                renderPhase = leftRenderPhase.Next(frameState, leftLayer);
            }
            else
            {
                logger.Trace("Frame skipped");
                renderer.SkipFrame(frameState);
            }
        }
        else if (renderPhase is RightRenderPhase rightRenderPhase)
        {
            logger.Trace("Render right eye");
            var rightLayer = renderer.RenderEye(rightRenderPhase.CreateEyeRender(), inputManager.GetAimLine(AimType.Head, rightRenderPhase.VRInputData));
            renderer.EndFrame(rightRenderPhase.FrameState, rightRenderPhase.Views, [rightRenderPhase.LeftLayer, rightLayer]);
            logger.Trace("End frame");
            renderPhase = null;
        }
        if (VRSessionData is VRSessionData phase)
        {
            switch (eye)
            {
                case Eye.Left:
                    {
                        logger.Trace("Switching camera phase to right eye");
                        phase.ResetGameCamera();
                        eye = Eye.Right;
                        renderPhase = new LeftRenderPhase(phase.Views, waitFrameTask!, phase.VRInputData);
                        waitFrameTask = null;
                        break;
                    }
                case Eye.Right:
                    {
                        VRSessionData = null;
                        break;
                    }
                default: break;
            }
        }
        return shouldPresent;
    }

    public void OnSessionEnd()
    {
        // Ensure we end the frame if we need to end the session
        VRSessionData = null;
        if (renderPhase is LeftRenderPhase left)
        {
            renderPhase = null;
            renderer.SkipWaitedFrame(left.WaitFrameTask);
        }
        if (renderPhase is RightRenderPhase right)
        {
            renderer.SkipFrame(right.FrameState);
        }
        renderPhase = null;
        if (waitFrameTask is Task<FrameState> task)
        {
            waitFrameTask = null;
            renderer.SkipWaitedFrame(task);
        }
        framePrediction.Reset();
    }
}