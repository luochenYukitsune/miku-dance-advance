using System.Numerics;
using System.Runtime.CompilerServices;
using Mmd.Modern.Application;
using Mmd.Modern.Physics.Bepu;
using Mmd.Modern.Physics.Bullet;

namespace Mmd.Modern.Physics.Runtime;

/// <summary>Composes the rigid and soft owners for a project's selected physics backend.</summary>
public static class ProjectPhysicsRuntime
{
    /// <summary>Creates a provider whose backend calls each return a fresh owner. Pose initialization
    /// is host policy and does not advance the authored animation clock.</summary>
    public static IProjectPhysicsBackendProvider CreateProjectProvider(int poseInitializationSubsteps = 120)
        => new ProjectSettingsBackendProvider(
            (settings, _) => CreateRigid(settings), CreateRigid,
            (settings, _) => CreateSoftBody(settings), poseInitializationSubsteps);

    /// <summary>Creates a rigid owner from validated project settings, without initializing a world.</summary>
    public static ICharacterPhysicsMutableBackend CreateRigid(ProjectPhysicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        return CreateRigid(settings.EffectiveBackend, settings.Gravity, settings.GroundEnabled ? 0 : null,
            settings.CoupledSoftBodies);
    }

    /// <summary>Creates the requested owner. Without a saved project, HostDefault uses the new-project default.</summary>
    public static ICharacterPhysicsMutableBackend CreateRigid(ProjectPhysicsBackend backend,
        Vector3? gravity = null, float? groundY = 0, bool coupledSoftBodies = false)
    {
        if (backend == ProjectPhysicsBackend.HostDefault) backend = ProjectPhysicsSettings.NewProjectDefault;
        return backend switch
        {
            ProjectPhysicsBackend.BepuMmd => new MmdBepuPhysicsBackend(gravity, groundY, coupledSoftBodies),
            ProjectPhysicsBackend.Bullet => CreateBulletRigid(gravity, groundY, coupledSoftBodies),
            ProjectPhysicsBackend.Bepu when !coupledSoftBodies => new BepuCharacterPhysicsBackend(gravity, groundY),
            ProjectPhysicsBackend.Bepu => throw LegacyCouplingUnavailable(),
            _ => throw new ArgumentOutOfRangeException(nameof(backend), backend, "Unknown physics backend.")
        };
    }

    private static ISoftBodyBackend CreateSoftBody(ProjectPhysicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        float? groundY = settings.GroundEnabled ? 0 : null;
        return settings.EffectiveBackend switch
        {
            ProjectPhysicsBackend.BepuMmd => new MmdBepuSoftBodyBackend(settings.Gravity, groundY),
            ProjectPhysicsBackend.Bepu when settings.CoupledSoftBodies => throw LegacyCouplingUnavailable(),
            ProjectPhysicsBackend.Bullet or ProjectPhysicsBackend.Bepu => CreateBulletSoft(settings.Gravity, groundY),
            _ => throw new ArgumentOutOfRangeException(nameof(settings), "Unknown physics backend.")
        };
    }

    private static ProjectPhysicsCapabilityException LegacyCouplingUnavailable()
        => new(ProjectPhysicsBackend.Bepu, "coupledSoftBodies",
            "The legacy Bepu backend does not support coupled soft bodies. Select MMD BEPU or Bullet.");

    // A managed-only install can JIT both dispatchers without resolving the optional Bullet assembly.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ICharacterPhysicsMutableBackend CreateBulletRigid(Vector3? gravity, float? groundY, bool coupled)
        => new BulletCharacterPhysicsBackend(gravity, groundY, coupled);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ISoftBodyBackend CreateBulletSoft(Vector3 gravity, float? groundY)
        => new SoftBodyBulletBackend(gravity, groundY);
}

/// <summary>A neutral failure identity lets hosts explain unsupported settings in their own language.</summary>
public sealed class ProjectPhysicsCapabilityException(ProjectPhysicsBackend backend, string capability, string message)
    : NotSupportedException(message)
{
    public ProjectPhysicsBackend Backend { get; } = backend;
    public string Capability { get; } = capability;
}
