using System;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.PostEffect;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Common.Math;
using LiteShade.Configuration;
using LiteShade.Helpers;
using LiteShade.Profiles;
using CameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;
using RenderCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Camera;
using SceneCameraManager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager;

namespace LiteShade.Graphics;

internal sealed unsafe class DepthOfField : IDisposable
{
    private const int SpectatorCameraIndex = 3;
    private const int AimingCameraIndex = 4;

    public readonly record struct Settings(FocusMode Focus, float FocusDistance, float FNumber, PauseOptions Pauses);

    private readonly ProfileService _profiles;

    private readonly Hook<Manager.Delegates.Render>? _hook;
    private readonly PostEffectDepthOfFieldCocLut.PostEffectDepthOfFieldCocLutVirtualTable* _cocVTable;
    private volatile string _status = "Disabled";
    private volatile string _focusDescription = string.Empty;
    private volatile float _focusDistance;
    private ulong? _focusTargetId;
    private string _targetDescription = string.Empty;

    public string Status => _status;
    public string FocusDescription => _focusDescription;
    public float EffectiveFocusDistance => _focusDistance;

    public DepthOfField(ProfileService profiles)
    {
        _profiles = profiles;
        try
        {
            _cocVTable = PostEffectDepthOfFieldCocLut.StaticVirtualTablePointer;
            _hook = IGameInteropProvider.Get().HookFromAddress<Manager.Delegates.Render>(
                Manager.MemberFunctionPointers.Render, Render);
            _hook.Enable();
        }
        catch (Exception exception)
        {
            Dispose();
            _status = "Native depth of field unavailable";
            IPluginLog.Get().Error(exception, "Could not initialize native depth of field.");
        }
    }

    public void Dispose() => _hook?.Dispose();

    private void Render(Manager* renderManager)
    {
        if (!IFramework.Get().IsInFrameworkUpdateThread)
        {
            _hook!.Original(renderManager);
            return;
        }

        var (_, settings, _) = _profiles.RenderSettings;
        if (settings is not { } dof)
        {
            _status = "Disabled";
            _focusDescription = string.Empty;
            _focusDistance = 0;
            _focusTargetId = null;
            _hook!.Original(renderManager);
            return;
        }

        if (!CanApply(renderManager, dof.Pauses))
        {
            _focusDescription = string.Empty;
            _focusDistance = 0;
            _focusTargetId = null;
            _hook!.Original(renderManager);
            return;
        }

        var manager = PostEffectManager.Instance();
        var coc = Experimental.GetReadyDepthOfField(manager, PostEffectResources.Instance(), _cocVTable);
        if (coc == null || !TryGetFocus(dof, renderManager->MainCamera, out var distance, out var focusDescription)
            || !float.IsFinite(manager->DepthOfField.CocNormalizationDivisor) || manager->DepthOfField.CocNormalizationDivisor <= 0
            || !float.IsFinite(1f / manager->DepthOfField.CocNormalizationDivisor))
        {
            _status = "Waiting for depth of field resources";
            _focusDescription = string.Empty;
            _focusDistance = 0;
            _focusTargetId = null;
            _hook!.Original(renderManager);
            return;
        }

        var original = manager->DepthOfField;
        var nativeEnabled = (manager->Flags & PostEffectFlags.DepthOfField) != 0;
        _focusDescription = focusDescription;
        _focusDistance = distance;

        manager->DepthOfField.UseUpdatedDepthOfField = true;
        manager->DepthOfField.UseManualDepthOfField = false;
        manager->DepthOfField.UseFocusDistanceOverride = true;
        manager->DepthOfField.FocusDistance = distance;
        manager->DepthOfField.FNumber = dof.FNumber;
        manager->DepthOfField.NearBlurRate = 1;
        manager->DepthOfField.FarBlurRate = 1;
        manager->DepthOfField.EffectMaskRate = 0.5f;
        manager->DepthOfField.PreviousFrameWeight = 0;
        manager->DepthOfField.PreviousRangeScale = 0.1f;

        manager->Flags |= PostEffectFlags.DepthOfField;

        try
        {
            _hook!.Original(renderManager);
            _status = "Active";
        }
        finally
        {
            if (PostEffectManager.Instance() == manager)
            {
                manager->DepthOfField = original;
                if (!nativeEnabled)
                {
                    manager->Flags &= ~PostEffectFlags.DepthOfField;
                }

                coc->ResetHistory = true;
            }
        }
    }

    private bool CanApply(Manager* manager, PauseOptions pauses)
    {
        var conditions = ICondition.Get();
        if (!IClientState.Get().IsLoggedIn || conditions[ConditionFlag.BetweenAreas] || conditions[ConditionFlag.BetweenAreas51]
            || manager->Is3DRenderingDisabled || manager->InitializationFlags != uint.MaxValue
            || (manager->Views[(int)Manager.RenderViews.Main].Flags & 3) != 3
            || manager->MainCamera == null)
        {
            _status = "Waiting for the main scene";
            return false;
        }

        var cameras = CameraManager.Instance();
        if (cameras != null && cameras->ActiveCameraIndex is SpectatorCameraIndex or AimingCameraIndex)
        {
            _status = "Paused for this camera";
            return false;
        }

        if ((pauses & PauseOptions.FirstPerson) != 0 && IsNormalCamera(cameras, CameraZoomMode.FirstPerson))
        {
            _status = "Paused in first person";
            return false;
        }

        var graphics = GraphicsConfig.Instance();
        if (graphics == null)
        {
            _status = "Waiting for graphics settings";
            return false;
        }

        if ((pauses & EffectPauseState.GetActive(graphics, conditions)) != 0)
        {
            _status = "Paused";
            return false;
        }

        return true;
    }

    private static bool IsNormalCamera(CameraManager* cameras, CameraZoomMode zoomMode)
    {
        if (cameras == null || cameras->ActiveCameraIndex != 0)
        {
            return false;
        }

        var camera = cameras->Camera;
        if (camera == null || camera->ZoomMode != zoomMode)
        {
            return false;
        }

        return !GameMain.IsInGPose() && !GameMain.IsInIdleCam();
    }

    private bool TryGetFocus(Settings settings, RenderCamera* renderCamera, out float distance, out string description)
    {
        distance = settings.FocusDistance;
        description = "Fixed distance";
        ulong? focusTargetId = null;
        var cameras = CameraManager.Instance();
        var activeCamera = cameras != null && CameraManager.MemberFunctionPointers.GetActiveCamera != null
            ? cameras->GetActiveCamera() : null;
        var camera = activeCamera == null ? null : &activeCamera->SceneCamera;
        if (camera == null || camera->RenderCamera != renderCamera)
        {
            var sceneCameras = SceneCameraManager.Instance();
            if (sceneCameras == null || (uint)sceneCameras->CameraIndex >= sceneCameras->Cameras.Length)
            {
                return false;
            }

            camera = sceneCameras->CurrentCamera;
        }

        if (camera == null || renderCamera == null || camera->RenderCamera != renderCamera || renderCamera->IsOrtho)
        {
            return false;
        }

        var fov = renderCamera->FoV;
        if (!float.IsFinite(fov) || fov <= 0 || fov >= MathF.PI
            || !float.IsFinite(settings.FNumber) || settings.FNumber <= 0)
        {
            return false;
        }

        if (settings.Focus != FocusMode.Manual)
        {
            var hasCameraFocus = (camera->Flags & 1) != 0;
            var cameraFocus = settings.Focus == FocusMode.Target ? "Camera look-at (target unavailable)" : "Camera look-at";
            distance = hasCameraFocus ? -Vector4.Transform(new Vector4(camera->LookAtVector, 1f), renderCamera->ViewMatrix).Z : 5f;
            if (IsNormalCamera(cameras, CameraZoomMode.ThirdPerson) && activeCamera == cameras->Camera
                && camera == &activeCamera->SceneCamera)
            {
                hasCameraFocus = true;
                cameraFocus = settings.Focus == FocusMode.Target ? "Camera distance (target unavailable)" : "Camera distance";
                distance = activeCamera->InterpDistance;
            }

            if (!float.IsFinite(distance) || distance < 0.5f)
            {
                hasCameraFocus = false;
                distance = 5f;
            }

            distance = MathF.Max(distance, 0.5f);
            description = hasCameraFocus ? cameraFocus : "Camera fallback (5 yalms)";

            if (settings.Focus == FocusMode.Target)
            {
                if (!hasCameraFocus)
                {
                    description = "Camera fallback (5 yalms, target unavailable)";
                }

                var targets = ITargetManager.Get();
                var target = GameMain.IsInGPose() ? targets.GPoseTarget : targets.Target;
                if (target != null && target.IsValid())
                {
                    Vector3 center = default;
                    ((GameObject*)target.Address)->GetCenterPosition(&center);

                    if (TryGetTargetDepth(center, renderCamera, out var depth))
                    {
                        distance = MathF.Max(depth, 0.5f);
                        focusTargetId = target.GameObjectId;
                        if (_focusTargetId != focusTargetId)
                        {
                            var name = target.Name.TextValue;
                            _targetDescription = string.IsNullOrWhiteSpace(name) ? "Target" : $"Target: {name}";
                        }

                        description = _targetDescription;
                    }
                }
            }
        }

        _focusTargetId = focusTargetId;
        var device = Device.Instance();

        // Calculation taken from DepthOfFieldCocLut_Update
        var focalLength = 0.012f / MathF.Tan(fov * 0.5f);
        var cocFactor = focalLength * focalLength / ((distance - focalLength) * settings.FNumber) * 45000f;
        return device != null && device->Width > 0 && float.IsFinite(distance) && distance > focalLength
            && float.IsFinite(focalLength) && focalLength > 0 && float.IsFinite(cocFactor) && cocFactor > 0;
    }

    private static bool TryGetTargetDepth(Vector3 center, RenderCamera* camera, out float depth)
    {
        var viewCenter = Vector4.Transform(new Vector4(center, 1f), camera->ViewMatrix);
        depth = -viewCenter.Z;
        if (!float.IsFinite(depth) || depth <= 0)
        {
            return false;
        }

        viewCenter.W = 1f;
        var clipCenter = Vector4.Transform(viewCenter, camera->ProjectionMatrix);
        if (!float.IsFinite(clipCenter.W) || clipCenter.W <= 0)
        {
            return false;
        }

        var insideHorizontalBounds = MathF.Abs(clipCenter.X) <= clipCenter.W;
        var insideVerticalBounds = MathF.Abs(clipCenter.Y) <= clipCenter.W;
        var insideDepthRange = clipCenter.Z >= 0 && clipCenter.Z <= clipCenter.W;
        return insideHorizontalBounds && insideVerticalBounds && insideDepthRange;
    }
}
