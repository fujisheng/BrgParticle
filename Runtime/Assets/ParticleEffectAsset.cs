using System;
using UnityEngine;

namespace BrgParticle
{
    public enum ParticleBackend { Automatic, Burst, Compute }
    public enum ParticleSpace { World, Local, Custom }
    public enum EmissionShape { Point, Box, Sphere, Cone, MeshSurface, Hemisphere, Circle, Edge, Donut, Rectangle, BoxEdge }
    public enum ParticleGeometry { Billboard, AxialBillboard, VelocityBillboard, Mesh, Trail, HorizontalBillboard, VerticalBillboard }
    public enum ParticleBlend { Alpha, Additive, WeightedOit, DepthBuckets, SceneSortedAlpha, AlphaClip, Distortion, Opaque }
    public enum ParticleRenderAlignment { Auto = 0, View = 1, World = 2, Local = 3, Facing = 4, Velocity = 5 }
    public enum ShapeArcMode { Random = 0, Loop = 1, PingPong = 2, BurstSpread = 3 }
    public enum ParticleCollision { Disabled, Plane, Sphere, Box, Scene }
    public enum ParticleEventType { Birth, Death, Collision }
    public enum ParticleTrailMode { Off, Particle, Emitter, Ribbon }
    public enum TrailTextureMode { Stretch, Tile, DistributePerSegment, RepeatPerSegment }
    public enum ParticleScalingMode { Hierarchy, Local, Shape }
    public enum ParticleInheritVelocityMode { Initial, Current }
    public enum ParticleShapeEmitFrom { Volume, Shell, Edge }

    [Flags]
    public enum ParticleSubEmitterInherit
    {
        None = 0,
        Color = 1,
        Size = 2,
        Rotation = 4,
        Lifetime = 8
    }

    [Serializable]
    public struct ParticleBurst
    {
        [Min(0)] public float Time;
        [Min(1)] public int Count;
        [Min(0)] public int MaxCount;
        [Min(0)] public int Cycles;
        [Min(0)] public float RepeatInterval;
        [Range(0, 1)] public float Probability;

        public int EffectiveCycles => Cycles <= 0 ? 1 : Cycles;
        public int EffectiveMaxCount => MaxCount > Count ? MaxCount : Count;
        public float EffectiveProbability => Probability <= 0 ? 1f : Mathf.Clamp01(Probability);
    }

    [Serializable]
    public struct SubEmitter
    {
        [Min(0)] public int EmitterIndex;
        public ParticleEventType Event;
        [Min(1)] public int Count;
        [Range(0, 1)] public float Probability;
        public ParticleSubEmitterInherit Inherit;

        public float EffectiveProbability => Probability <= 0 ? 1f : Mathf.Clamp01(Probability);
    }

    [Serializable]
    public sealed class ParticleTrailSettings
    {
        public ParticleTrailMode Mode;
        public bool DieWithSource;
        public bool WorldSpace = true;
        [Min(1)] public int RibbonCount = 1;
        [Min(.001f)] public float Lifetime = .6f;
        [Min(.001f)] public float MinDistance = .05f;
        [Min(.001f)] public float MaxSampleInterval = .08f;
        [Min(.001f)] public float BreakDistance = 5f;
        [Min(0f)] public float Width = .15f;
        [Min(1f)] public float MiterLimit = 2f;
        public Vector3 Axis;
        public TrailTextureMode TextureMode;
        [Min(.001f)] public float TileLength = 1f;
        public bool SizeAffectsWidth;
        public bool InheritParticleColor = true;
        public AnimationCurve WidthOverLength = AnimationCurve.Linear(0, 1, 1, 0);
        public Gradient ColorOverLength = new Gradient();
        public Gradient ColorOverLifetime = new Gradient();
        public Material Material;

        internal ParticleTrailSettings Snapshot()
        {
            var copy = (ParticleTrailSettings)MemberwiseClone();
            if (WidthOverLength != null)
                copy.WidthOverLength = CopyCurve(WidthOverLength);
            if (ColorOverLength != null)
                copy.ColorOverLength = CopyGradient(ColorOverLength);
            if (ColorOverLifetime != null)
                copy.ColorOverLifetime = CopyGradient(ColorOverLifetime);
            return copy;
        }

        internal static AnimationCurve CopyCurve(AnimationCurve source)
        {
            if (source == null)
                return null;
            return new AnimationCurve(source.keys)
            {
                preWrapMode = source.preWrapMode,
                postWrapMode = source.postWrapMode
            };
        }

        internal static Gradient CopyGradient(Gradient source)
        {
            if (source == null)
                return null;
            var copy = new Gradient { mode = source.mode };
            copy.SetKeys(source.colorKeys, source.alphaKeys);
            return copy;
        }
    }

    [Serializable]
    public sealed class ParticleEmitterSettings
    {
        public string Name = "Emitter";
        [Tooltip("Relative transform path used by the offline animation baker. An empty path binds to the effect root.")]
        public string AnimationPath = "";

        // Main module
        public ParticleSpace Space;
        public ParticleScalingMode ScalingMode;
        public Vector3 Offset;
        public Vector3 Rotation;
        public bool Loop = true;
        public bool Prewarm;
        public bool OnlySubEmitter;
        [Min(.001f)] public float Duration = 2f;
        [Min(0)] public float StartDelay;
        [Min(0)] public float SimulationSpeed = 1f;
        [Min(0)] public float Rate = 15f;
        public bool UseRateOverTimeCurve;
        public AnimationCurve RateOverTimeCurve = AnimationCurve.Constant(0, 1, 1);
        [Min(0)] public float RateOverDistance;
        [Min(1)] public int MaxParticles = 1024;
        public int Priority;
        public ParticleBurst[] Bursts = Array.Empty<ParticleBurst>();

        // Shape module
        public EmissionShape Shape;
        public ParticleShapeEmitFrom ShapeEmitFrom;
        public Vector3 ShapeSize = Vector3.one;
        public Vector3 ShapeScale = Vector3.one;
        public Vector3 ShapeOffset;
        public Vector3 ShapeRotation;
        public bool ShapeZForward;
        [Range(0, 1)] public float ShapeSphericalDirection;
        [Min(0)] public float ShapeRandomPosition;
        [Min(0)] public float ShapeRadius;
        [Range(0, 1)] public float ShapeRadiusThickness = 1f;
        [Min(0)] public float ShapeLength;
        [Min(0)] public float DonutRadius = .2f;
        [Range(0, 360)] public float ShapeArc = 360f;
        public ShapeArcMode ShapeArcMode = ShapeArcMode.Random;
        [Range(0, 1)] public float ShapeArcSpread;
        [Range(0, 180)] public float ConeAngle = 25;
        public bool AlignToDirection;
        [Range(0, 1)] public float RandomizeDirection;
        public Mesh EmissionMesh;

        // Initial particle properties
        public Vector2 Lifetime = new Vector2(1f, 2f);
        public bool UseStartLifetimeCurve;
        public AnimationCurve StartLifetimeCurve = AnimationCurve.Constant(0, 1, 1);
        public Vector2 Speed = new Vector2(1f, 2f);
        public bool UseStartSpeedCurve;
        public AnimationCurve StartSpeedCurve = AnimationCurve.Constant(0, 1, 1);
        public Vector2 Size = new Vector2(.2f, .3f);
        public bool UseStartSizeCurve;
        public AnimationCurve StartSizeCurve = AnimationCurve.Constant(0, 1, 1);
        public bool Use3DStartSize;
        public Vector3 StartSize3DMin = new Vector3(.2f, .2f, .2f);
        public Vector3 StartSize3DMax = new Vector3(.3f, .3f, .3f);
        public Vector2 Angle;
        [Range(0, 1)] public float FlipRotation;
        public Vector3 FlipAxes;
        public bool Use3DStartRotation;
        public Vector3 StartRotation3DMin;
        public Vector3 StartRotation3DMax;
        [ColorUsage(true, true)] public Color StartColor = Color.white;
        public bool UseRandomStartColor;
        [ColorUsage(true, true)] public Color StartColorMax = Color.white;
        public bool UseStartColorGradient;
        public bool StartColorRandomFromGradient;
        public Gradient StartColorGradient = new Gradient();
        public bool ApplyActiveColorSpace = true;

        // Forces, velocity, drag, limit, inherit
        public Vector3 Force;
        public float GravityModifier;
        public bool UseRandomGravityModifier;
        public float GravityModifierMax;
        [Min(0)] public float Drag;
        public bool DragMultiplyBySize;
        public bool DragMultiplyByVelocity;
        public bool UseVelocityOverLifetimeModule;
        public ParticleSpace VelocitySpace = ParticleSpace.Local;
        public AnimationCurve VelocityLinearX = AnimationCurve.Constant(0, 1, 0);
        public AnimationCurve VelocityLinearY = AnimationCurve.Constant(0, 1, 0);
        public AnimationCurve VelocityLinearZ = AnimationCurve.Constant(0, 1, 0);
        public Vector3 VelocityOrbital;
        public Vector3 VelocityOrbitalOffset;
        public bool UseVelocityOrbitalCurves;
        public AnimationCurve VelocityOrbitalX = AnimationCurve.Constant(0, 1, 0);
        public AnimationCurve VelocityOrbitalY = AnimationCurve.Constant(0, 1, 0);
        public AnimationCurve VelocityOrbitalZ = AnimationCurve.Constant(0, 1, 0);
        public float VelocityRadial;

        public bool UseLimitVelocity;
        [Min(0)] public float SpeedLimit = 1f;
        public bool UseSeparateLimitAxes;
        public Vector3 SpeedLimit3D = Vector3.one;
        [Range(0, 1)] public float LimitDampen = .5f;
        public bool UseLimitVelocityCurve;
        public AnimationCurve SpeedLimitCurve = AnimationCurve.Constant(0, 1, 1);
        public AnimationCurve LimitDragCurve = AnimationCurve.Constant(0, 1, 0);

        public bool UseInheritVelocity;
        public ParticleInheritVelocityMode InheritVelocityMode;
        public float InheritVelocityMultiplier = 1f;

        public bool UseForceOverLifetime;
        public ParticleSpace ForceSpace = ParticleSpace.Local;
        public AnimationCurve ForceCurveX = AnimationCurve.Constant(0, 1, 0);
        public AnimationCurve ForceCurveY = AnimationCurve.Constant(0, 1, 0);
        public AnimationCurve ForceCurveZ = AnimationCurve.Constant(0, 1, 0);

        // True 3D Simplex / Curl Noise
        [Min(0)] public float Noise;
        [Min(.001f)] public float NoiseFrequency = 1f;
        public float NoiseScrollSpeed = .5f;
        [Range(1, 3)] public int NoiseOctaves = 1;
        public Vector3 NoiseStrengthAxes = Vector3.one;
        public float NoisePositionAmount = 1f;
        public float NoiseRotationAmount;
        public float NoiseSizeAmount;
        public bool NoiseCurl;

        // Lifetime & by-speed curves
        public AnimationCurve VelocityOverLifetime = AnimationCurve.Constant(0, 1, 1);
        public AnimationCurve SizeOverLifetime = AnimationCurve.Constant(0, 1, 1);
        public bool UseRandomSizeOverLifetime;
        public AnimationCurve SizeOverLifetimeMax = AnimationCurve.Constant(0, 1, 1);
        public bool Use3DSizeOverLifetime;
        public AnimationCurve SizeOverLifetimeX = AnimationCurve.Constant(0, 1, 1);
        public AnimationCurve SizeOverLifetimeY = AnimationCurve.Constant(0, 1, 1);
        public AnimationCurve SizeOverLifetimeZ = AnimationCurve.Constant(0, 1, 1);
        public AnimationCurve RotationOverLifetime = AnimationCurve.Constant(0, 1, 0);
        public bool UseAngularVelocity;
        public bool UseRandomRotationOverLifetime;
        public AnimationCurve RotationOverLifetimeMax = AnimationCurve.Constant(0, 1, 0);
        public bool Use3DRotationOverLifetime;
        public bool UseRandom3DRotationOverLifetime;
        public AnimationCurve RotationOverLifetimeX = AnimationCurve.Constant(0, 1, 0);
        public AnimationCurve RotationOverLifetimeY = AnimationCurve.Constant(0, 1, 0);
        public AnimationCurve RotationOverLifetimeZ = AnimationCurve.Constant(0, 1, 0);
        public AnimationCurve RotationOverLifetimeXMax = AnimationCurve.Constant(0, 1, 0);
        public AnimationCurve RotationOverLifetimeYMax = AnimationCurve.Constant(0, 1, 0);
        public AnimationCurve RotationOverLifetimeZMax = AnimationCurve.Constant(0, 1, 0);
        public Gradient ColorOverLifetime = new Gradient();
        public bool UseRandomColorOverLifetime;
        public Gradient ColorOverLifetimeMax = new Gradient();

        public bool UseColorBySpeed;
        public Gradient ColorBySpeed = new Gradient();
        public Vector2 ColorBySpeedRange = new Vector2(0, 1);
        public bool UseSizeBySpeed;
        public AnimationCurve SizeBySpeed = AnimationCurve.Constant(0, 1, 1);
        public Vector2 SizeBySpeedRange = new Vector2(0, 1);

        // Collision
        public ParticleCollision Collision;
        public Vector3 CollisionCenter;
        public Vector3 CollisionSize = Vector3.one;
        public LayerMask CollisionMask = -1;
        [Range(0, 1)] public float Bounce = .5f;
        [Range(0, 1)] public float CollisionDampen;
        [Range(0, 1)] public float CollisionLifetimeLoss;
        [Min(0)] public float CollisionRadiusScale;
        public bool KillOnCollide;

        // Sub-emitters
        public SubEmitter[] SubEmitters = Array.Empty<SubEmitter>();

        // Custom Data streams (Shader Graph / Uber Shader)
        public bool UseCustomData1;
        public AnimationCurve Custom1X = AnimationCurve.Constant(0, 1, 0);
        public AnimationCurve Custom1Y = AnimationCurve.Constant(0, 1, 0);
        public AnimationCurve Custom1Z = AnimationCurve.Constant(0, 1, 0);
        public AnimationCurve Custom1W = AnimationCurve.Constant(0, 1, 0);
        public bool UseCustomData2;
        public AnimationCurve Custom2X = AnimationCurve.Constant(0, 1, 0);
        public AnimationCurve Custom2Y = AnimationCurve.Constant(0, 1, 0);
        public AnimationCurve Custom2Z = AnimationCurve.Constant(0, 1, 0);
        public AnimationCurve Custom2W = AnimationCurve.Constant(0, 1, 0);

        // Renderer & Texture Sheet Animation
        public bool RenderParticles = true;
        public ParticleGeometry Geometry;
        public ParticleRenderAlignment RenderAlignment = ParticleRenderAlignment.Auto;
        public bool MeshFlipIsUv;
        public ParticleBlend Blend = ParticleBlend.Additive;
        public bool AdditiveBeforeOit;
        public Mesh Mesh;
        public Material Material;
        [Min(0)] public int SubMesh;
        public Vector3 PivotOffset;
        public Vector3 Axis = Vector3.up;
        [Min(0)] public float Stretch = 1;
        [Min(0)] public float StretchLengthScale = 1f;
        public bool UseTightQuad;
        [Min(1)] public int TilesX = 1;
        [Min(1)] public int TilesY = 1;
        [Min(0.01f)] public float FlipbookCycles = 1f;
        public Vector2 FlipbookStartFrame;
        [Min(0)] public float FlipbookFps;
        public bool FlipbookBlending = true;
        public bool FlipbookSingleRow;
        public bool FlipbookRandomRow;
        [Min(0)] public int FlipbookRow;
        public bool FlipbookUseFrameCurve;
        public AnimationCurve FlipbookFrameOverTime = AnimationCurve.Linear(0, 0, 1, 1);
        public bool FlipbookStaticRandomFrame;
        [Min(0)] public float SoftDistance;
        public bool Lit;
        public bool CastShadows;
        [Range(0, 31)] public int Layer;
        public int RendererPriority;
        public ParticleTrailSettings Trail = new ParticleTrailSettings();

        public bool Needs3DTransform =>
            Use3DStartSize || Use3DStartRotation || Use3DSizeOverLifetime || Use3DRotationOverLifetime || UseRandom3DRotationOverLifetime;

        internal ParticleEmitterSettings Snapshot()
        {
            var copy = (ParticleEmitterSettings)MemberwiseClone();
            copy.Bursts = Bursts != null ? (ParticleBurst[])Bursts.Clone() : Array.Empty<ParticleBurst>();
            copy.SubEmitters = SubEmitters != null ? (SubEmitter[])SubEmitters.Clone() : Array.Empty<SubEmitter>();
            copy.Trail = Trail?.Snapshot();
            copy.RateOverTimeCurve = ParticleTrailSettings.CopyCurve(RateOverTimeCurve);
            copy.StartLifetimeCurve = ParticleTrailSettings.CopyCurve(StartLifetimeCurve);
            copy.StartSpeedCurve = ParticleTrailSettings.CopyCurve(StartSpeedCurve);
            copy.StartSizeCurve = ParticleTrailSettings.CopyCurve(StartSizeCurve);
            copy.StartColorGradient = ParticleTrailSettings.CopyGradient(StartColorGradient);
            copy.VelocityOverLifetime = ParticleTrailSettings.CopyCurve(VelocityOverLifetime);
            copy.SizeOverLifetime = ParticleTrailSettings.CopyCurve(SizeOverLifetime);
            copy.SizeOverLifetimeMax = ParticleTrailSettings.CopyCurve(SizeOverLifetimeMax);
            copy.RotationOverLifetime = ParticleTrailSettings.CopyCurve(RotationOverLifetime);
            copy.RotationOverLifetimeMax = ParticleTrailSettings.CopyCurve(RotationOverLifetimeMax);
            copy.ColorOverLifetime = ParticleTrailSettings.CopyGradient(ColorOverLifetime);
            copy.ColorOverLifetimeMax = ParticleTrailSettings.CopyGradient(ColorOverLifetimeMax);
            copy.VelocityLinearX = ParticleTrailSettings.CopyCurve(VelocityLinearX);
            copy.VelocityLinearY = ParticleTrailSettings.CopyCurve(VelocityLinearY);
            copy.VelocityLinearZ = ParticleTrailSettings.CopyCurve(VelocityLinearZ);
            copy.VelocityOrbitalX = ParticleTrailSettings.CopyCurve(VelocityOrbitalX);
            copy.VelocityOrbitalY = ParticleTrailSettings.CopyCurve(VelocityOrbitalY);
            copy.VelocityOrbitalZ = ParticleTrailSettings.CopyCurve(VelocityOrbitalZ);
            copy.SpeedLimitCurve = ParticleTrailSettings.CopyCurve(SpeedLimitCurve);
            copy.LimitDragCurve = ParticleTrailSettings.CopyCurve(LimitDragCurve);
            copy.ForceCurveX = ParticleTrailSettings.CopyCurve(ForceCurveX);
            copy.ForceCurveY = ParticleTrailSettings.CopyCurve(ForceCurveY);
            copy.ForceCurveZ = ParticleTrailSettings.CopyCurve(ForceCurveZ);
            copy.SizeOverLifetimeX = ParticleTrailSettings.CopyCurve(SizeOverLifetimeX);
            copy.SizeOverLifetimeY = ParticleTrailSettings.CopyCurve(SizeOverLifetimeY);
            copy.SizeOverLifetimeZ = ParticleTrailSettings.CopyCurve(SizeOverLifetimeZ);
            copy.RotationOverLifetimeX = ParticleTrailSettings.CopyCurve(RotationOverLifetimeX);
            copy.RotationOverLifetimeY = ParticleTrailSettings.CopyCurve(RotationOverLifetimeY);
            copy.RotationOverLifetimeZ = ParticleTrailSettings.CopyCurve(RotationOverLifetimeZ);
            copy.RotationOverLifetimeXMax = ParticleTrailSettings.CopyCurve(RotationOverLifetimeXMax);
            copy.RotationOverLifetimeYMax = ParticleTrailSettings.CopyCurve(RotationOverLifetimeYMax);
            copy.RotationOverLifetimeZMax = ParticleTrailSettings.CopyCurve(RotationOverLifetimeZMax);
            copy.ColorBySpeed = ParticleTrailSettings.CopyGradient(ColorBySpeed);
            copy.SizeBySpeed = ParticleTrailSettings.CopyCurve(SizeBySpeed);
            copy.FlipbookFrameOverTime = ParticleTrailSettings.CopyCurve(FlipbookFrameOverTime);
            copy.Custom1X = ParticleTrailSettings.CopyCurve(Custom1X);
            copy.Custom1Y = ParticleTrailSettings.CopyCurve(Custom1Y);
            copy.Custom1Z = ParticleTrailSettings.CopyCurve(Custom1Z);
            copy.Custom1W = ParticleTrailSettings.CopyCurve(Custom1W);
            copy.Custom2X = ParticleTrailSettings.CopyCurve(Custom2X);
            copy.Custom2Y = ParticleTrailSettings.CopyCurve(Custom2Y);
            copy.Custom2Z = ParticleTrailSettings.CopyCurve(Custom2Z);
            copy.Custom2W = ParticleTrailSettings.CopyCurve(Custom2W);
            return copy;
        }
    }

    [CreateAssetMenu(menuName = "BRG Particle/Effect", fileName = "ParticleEffect")]
    public sealed class ParticleEffectAsset : ScriptableObject
    {
        public const int CurrentVersion = 2;
        [SerializeField, HideInInspector] private int version = CurrentVersion;
        public int Version => version;

        public ParticleEmitterSettings[] Emitters = { new ParticleEmitterSettings() };
    }
}
