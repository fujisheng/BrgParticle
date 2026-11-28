using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

using BrgParticle;
using BrgParticle.Runtime.Simulation;

namespace BrgParticle.Editor.Migration
{
    [Serializable]
    public sealed class MigrationReport
    {
        public string SourceGuid;
        public string TargetGuid;
        public int Emitters;
        public List<string> Notes = new List<string>();
    }

    public struct ConversionOptions
    {
        public bool WriteJsonReport;
        public bool ConvertUrpMaterialsToUber;
    }

    public readonly struct ConversionResult
    {
        public readonly ParticleEffectAsset Asset;
        public readonly MigrationReport Report;
        internal ConversionResult(ParticleEffectAsset asset, MigrationReport report)
        {
            Asset = asset;
            Report = report;
        }
    }

    public static class ParticleSystemImporter
    {
        public static MigrationReport Analyze(GameObject source)
        {
            Build(source, null, false, out var report);
            return report;
        }

        public static ConversionResult ConvertCopy(GameObject source, string outputPath, in ConversionOptions options)
        {
            string dir = Path.GetDirectoryName(outputPath);
            var emitters = Build(source, dir, options.ConvertUrpMaterialsToUber, out var report);
            if (emitters.Length == 0)
                return new ConversionResult(null, report);
            if (string.IsNullOrEmpty(outputPath) || !outputPath.StartsWith("Assets/", StringComparison.Ordinal) ||
                outputPath.Contains("..") || !outputPath.EndsWith(".asset", StringComparison.Ordinal) ||
                !AssetDatabase.IsValidFolder(dir))
                throw new ArgumentException("Choose an .asset path in an existing Assets directory.", nameof(outputPath));
            var asset = ScriptableObject.CreateInstance<ParticleEffectAsset>();
            asset.Emitters = emitters;
            outputPath = AssetDatabase.GenerateUniqueAssetPath(outputPath);
            AssetDatabase.CreateAsset(asset, outputPath);
            report.TargetGuid = AssetDatabase.AssetPathToGUID(outputPath);
            if (!EffectCompiler.TryCompile(asset, out _, out var invalid))
                foreach (var error in invalid.Errors)
                    report.Notes.Add("Validation: " + error);
            if (options.WriteJsonReport)
            {
                var jsonPath = AssetDatabase.GenerateUniqueAssetPath(Path.ChangeExtension(outputPath, ".migration.json"));
                File.WriteAllText(jsonPath, JsonUtility.ToJson(report, true));
                AssetDatabase.ImportAsset(jsonPath);
            }
            AssetDatabase.SaveAssets();
            return new ConversionResult(asset, report);
        }

        private static ParticleEmitterSettings[] Build(GameObject source, string materialOutputDir, bool convertMaterials, out MigrationReport report)
        {
            report = new MigrationReport();
            if (source == null)
            {
                report.Notes.Add("Select a GameObject or prefab with Particle System components.");
                return Array.Empty<ParticleEmitterSettings>();
            }
            string path = AssetDatabase.GetAssetPath(source);
            if (!string.IsNullOrEmpty(path))
                report.SourceGuid = AssetDatabase.AssetPathToGUID(path);
            var systems = source.GetComponentsInChildren<ParticleSystem>(true);
            report.Emitters = systems.Length;
            var result = new ParticleEmitterSettings[systems.Length];
            var indices = new Dictionary<ParticleSystem, int>(systems.Length);
            var convertedMaterials = new Dictionary<Material, Material>();
            for (int n = 0; n < systems.Length; n++)
            {
                indices.Add(systems[n], n);
                result[n] = ConvertEmitter(source.transform, systems[n], materialOutputDir, convertMaterials, convertedMaterials, report);
            }
            for (int i = 0; i < systems.Length; i++)
            {
                var module = systems[i].subEmitters;
                var links = new List<SubEmitter>();
                for (int child = 0; module.enabled && child < module.subEmittersCount; child++)
                {
                    var target = module.GetSubEmitterSystem(child);
                    if (target == null || !indices.TryGetValue(target, out int targetIndex))
                    {
                        report.Notes.Add(result[i].Name + ": external sub-emitter requires relinking.");
                        continue;
                    }
                    var type = module.GetSubEmitterType(child);
                    if (type != ParticleSystemSubEmitterType.Birth && type != ParticleSystemSubEmitterType.Death &&
                        type != ParticleSystemSubEmitterType.Collision)
                    {
                        report.Notes.Add(result[i].Name + ": unsupported sub-emitter event " + type);
                        continue;
                    }
                    var props = module.GetSubEmitterProperties(child);
                    var inherit = ParticleSubEmitterInherit.None;
                    if ((props & ParticleSystemSubEmitterProperties.InheritColor) != 0) inherit |= ParticleSubEmitterInherit.Color;
                    if ((props & ParticleSystemSubEmitterProperties.InheritSize) != 0) inherit |= ParticleSubEmitterInherit.Size;
                    if ((props & ParticleSystemSubEmitterProperties.InheritRotation) != 0) inherit |= ParticleSubEmitterInherit.Rotation;
                    if ((props & ParticleSystemSubEmitterProperties.InheritLifetime) != 0) inherit |= ParticleSubEmitterInherit.Lifetime;
                    links.Add(new SubEmitter
                    {
                        EmitterIndex = targetIndex,
                        Event = type == ParticleSystemSubEmitterType.Birth ? ParticleEventType.Birth :
                            type == ParticleSystemSubEmitterType.Death ? ParticleEventType.Death : ParticleEventType.Collision,
                        Count = result[targetIndex].Bursts.Length > 0 ? result[targetIndex].Bursts[0].Count : 1,
                        Probability = module.GetSubEmitterEmitProbability(child),
                        Inherit = inherit
                    });
                    result[targetIndex].OnlySubEmitter = true;
                }
                result[i].SubEmitters = links.ToArray();
            }
            return result;
        }

        private static ParticleEmitterSettings ConvertEmitter(Transform root, ParticleSystem system,
            string materialDir, bool convertMaterials, Dictionary<Material, Material> materialCache, MigrationReport report)
        {
            var main = system.main;
            var emission = system.emission;
            var shape = system.shape;
            var trails = system.trails;
            var texture = system.textureSheetAnimation;
            var renderer = system.GetComponent<ParticleSystemRenderer>();
            var name = system.name;

            var e = new ParticleEmitterSettings
            {
                Name = name,
                Offset = root.InverseTransformPoint(system.transform.position),
                Rotation = (Quaternion.Inverse(root.rotation) * system.transform.rotation).eulerAngles,
                Loop = main.loop, Prewarm = main.prewarm,
                Duration = Mathf.Max(.001f, main.duration),
                StartDelay = Mathf.Max(0f, main.startDelay.Evaluate(0, .5f)),
                Rate = emission.enabled ? emission.rateOverTime.Evaluate(0, .5f) : 0,
                RateOverDistance = emission.enabled ? emission.rateOverDistance.Evaluate(0, .5f) : 0,
                MaxParticles = main.maxParticles,
                Lifetime = Range(main.startLifetime, .0001f),
                Size = Range(main.startSize, .0001f),
                Speed = Range(main.startSpeed),
                Angle = Range(main.startRotation) * Mathf.Rad2Deg,
                StartColor = main.startColor.Evaluate(0, 0),
                Space = main.simulationSpace == ParticleSystemSimulationSpace.World ? ParticleSpace.World :
                    main.simulationSpace == ParticleSystemSimulationSpace.Custom ? ParticleSpace.Custom : ParticleSpace.Local,
                ScalingMode = main.scalingMode == ParticleSystemScalingMode.Local ? ParticleScalingMode.Local :
                    main.scalingMode == ParticleSystemScalingMode.Shape ? ParticleScalingMode.Shape : ParticleScalingMode.Hierarchy,
                GravityModifier = main.gravityModifier.Evaluate(0, .5f),
                Shape = EmissionShape.Point,
                Layer = system.gameObject.layer
            };

            if (main.startColor.mode == ParticleSystemGradientMode.TwoColors || main.startColor.mode == ParticleSystemGradientMode.RandomColor)
            {
                e.UseRandomStartColor = true;
                e.StartColor = main.startColor.Evaluate(0, 0);
                e.StartColorMax = main.startColor.Evaluate(0, 1);
            }

            if (main.startSize3D)
            {
                e.Use3DStartSize = true;
                var sx = Range(main.startSizeX, .0001f);
                var sy = Range(main.startSizeY, .0001f);
                var sz = Range(main.startSizeZ, .0001f);
                e.StartSize3DMin = new Vector3(sx.x, sy.x, sz.x);
                e.StartSize3DMax = new Vector3(sx.y, sy.y, sz.y);
            }

            if (main.startRotation3D)
            {
                e.Use3DStartRotation = true;
                var rx = Range(main.startRotationX) * Mathf.Rad2Deg;
                var ry = Range(main.startRotationY) * Mathf.Rad2Deg;
                var rz = Range(main.startRotationZ) * Mathf.Rad2Deg;
                e.StartRotation3DMin = new Vector3(rx.x, ry.x, rz.x);
                e.StartRotation3DMax = new Vector3(rx.y, ry.y, rz.y);
            }

            MapBursts(emission, e, report);

            if (shape.enabled)
            {
                e.AlignToDirection = shape.alignToDirection;
                e.RandomizeDirection = shape.randomDirectionAmount;
                e.ShapeArc = shape.arc;
                switch (shape.shapeType)
                {
                    case ParticleSystemShapeType.Box:
                        e.Shape = EmissionShape.Box; e.ShapeSize = shape.scale; e.ShapeEmitFrom = ParticleShapeEmitFrom.Volume; break;
                    case ParticleSystemShapeType.BoxShell:
                        e.Shape = EmissionShape.Box; e.ShapeSize = shape.scale; e.ShapeEmitFrom = ParticleShapeEmitFrom.Shell; break;
                    case ParticleSystemShapeType.Sphere:
                        e.Shape = EmissionShape.Sphere; e.ShapeSize = shape.scale * shape.radius * 2;
                        e.ShapeEmitFrom = shape.radiusThickness < 0.05f ? ParticleShapeEmitFrom.Shell : ParticleShapeEmitFrom.Volume; break;
                    case ParticleSystemShapeType.Hemisphere:
                        e.Shape = EmissionShape.Hemisphere; e.ShapeSize = shape.scale * shape.radius * 2;
                        e.ShapeEmitFrom = shape.radiusThickness < 0.05f ? ParticleShapeEmitFrom.Shell : ParticleShapeEmitFrom.Volume; break;
                    case ParticleSystemShapeType.Cone:
                    case ParticleSystemShapeType.ConeVolume:
                        e.Shape = EmissionShape.Cone; e.ConeAngle = shape.angle;
                        e.ShapeRadius = shape.radius;
                        e.ShapeLength = shape.shapeType == ParticleSystemShapeType.ConeVolume ? shape.length : 0f;
                        e.ShapeEmitFrom = shape.radiusThickness < 0.05f ? ParticleShapeEmitFrom.Shell : ParticleShapeEmitFrom.Volume; break;
                    case ParticleSystemShapeType.Circle:
                        e.Shape = EmissionShape.Circle; e.ShapeRadius = shape.radius;
                        e.ShapeEmitFrom = shape.radiusThickness < 0.05f ? ParticleShapeEmitFrom.Shell : ParticleShapeEmitFrom.Volume; break;
                    case ParticleSystemShapeType.SingleSidedEdge:
                        e.Shape = EmissionShape.Edge; e.ShapeSize = new Vector3(shape.radius * 2f, 1f, 1f); break;
                    case ParticleSystemShapeType.Donut:
                        e.Shape = EmissionShape.Donut; e.ShapeRadius = shape.radius; e.DonutRadius = shape.donutRadius; break;
                    case ParticleSystemShapeType.Mesh:
                        e.Shape = EmissionShape.MeshSurface; e.EmissionMesh = shape.mesh; break;
                    default:
                        report.Notes.Add(name + ": review unsupported shape " + shape.shapeType); break;
                }
            }

            if (system.velocityOverLifetime.enabled)
            {
                var vel = system.velocityOverLifetime;
                e.VelocityOverLifetime = SampleCurve(vel.speedModifier, 1f);
                e.UseVelocityOverLifetimeModule = true;
                e.VelocitySpace = vel.space == ParticleSystemSimulationSpace.World ? ParticleSpace.World : ParticleSpace.Local;
                e.VelocityLinearX = SampleCurve(vel.x, 1f);
                e.VelocityLinearY = SampleCurve(vel.y, 1f);
                e.VelocityLinearZ = SampleCurve(vel.z, 1f);
                e.VelocityOrbital = new Vector3(vel.orbitalX.Evaluate(0, .5f), vel.orbitalY.Evaluate(0, .5f), vel.orbitalZ.Evaluate(0, .5f));
                e.VelocityRadial = vel.radial.Evaluate(0, .5f);
            }

            if (system.limitVelocityOverLifetime.enabled)
            {
                var lim = system.limitVelocityOverLifetime;
                e.UseLimitVelocity = true;
                e.UseSeparateLimitAxes = lim.separateAxes;
                e.SpeedLimit = lim.limit.Evaluate(0, .5f);
                e.SpeedLimit3D = new Vector3(lim.limitX.Evaluate(0, .5f), lim.limitY.Evaluate(0, .5f), lim.limitZ.Evaluate(0, .5f));
                e.LimitDampen = lim.dampen;
                e.Drag += lim.drag.Evaluate(0, .5f);
            }

            if (system.inheritVelocity.enabled)
            {
                var inh = system.inheritVelocity;
                e.UseInheritVelocity = true;
                e.InheritVelocityMode = inh.mode == ParticleSystemInheritVelocityMode.Current
                    ? ParticleInheritVelocityMode.Current : ParticleInheritVelocityMode.Initial;
                e.InheritVelocityMultiplier = inh.curve.Evaluate(0, .5f);
            }

            if (system.forceOverLifetime.enabled)
            {
                var frc = system.forceOverLifetime;
                e.UseForceOverLifetime = true;
                e.ForceSpace = frc.space == ParticleSystemSimulationSpace.World ? ParticleSpace.World : ParticleSpace.Local;
                e.ForceCurveX = SampleCurve(frc.x, 1f);
                e.ForceCurveY = SampleCurve(frc.y, 1f);
                e.ForceCurveZ = SampleCurve(frc.z, 1f);
            }

            if (system.colorOverLifetime.enabled)
                e.ColorOverLifetime = SampleGradient(system.colorOverLifetime.color);

            if (system.colorBySpeed.enabled)
            {
                e.UseColorBySpeed = true;
                e.ColorBySpeed = SampleGradient(system.colorBySpeed.color);
                e.ColorBySpeedRange = system.colorBySpeed.range;
            }

            if (system.sizeOverLifetime.enabled)
            {
                var sol = system.sizeOverLifetime;
                if (sol.separateAxes)
                {
                    e.Use3DSizeOverLifetime = true;
                    e.SizeOverLifetimeX = SampleCurve(sol.x, 1f);
                    e.SizeOverLifetimeY = SampleCurve(sol.y, 1f);
                    e.SizeOverLifetimeZ = SampleCurve(sol.z, 1f);
                }
                else
                {
                    e.SizeOverLifetime = SampleCurve(sol.size, 1f);
                }
            }

            if (system.sizeBySpeed.enabled)
            {
                e.UseSizeBySpeed = true;
                e.SizeBySpeed = SampleCurve(system.sizeBySpeed.size, 1f);
                e.SizeBySpeedRange = system.sizeBySpeed.range;
            }

            if (system.rotationOverLifetime.enabled)
            {
                var rot = system.rotationOverLifetime;
                e.UseAngularVelocity = true;
                if (rot.separateAxes)
                {
                    e.Use3DRotationOverLifetime = true;
                    e.RotationOverLifetimeX = SampleCurve(rot.x, Mathf.Rad2Deg);
                    e.RotationOverLifetimeY = SampleCurve(rot.y, Mathf.Rad2Deg);
                    e.RotationOverLifetimeZ = SampleCurve(rot.z, Mathf.Rad2Deg);
                }
                else
                {
                    e.RotationOverLifetime = SampleCurve(rot.z, Mathf.Rad2Deg);
                }
            }

            if (system.noise.enabled)
            {
                var noise = system.noise;
                e.Noise = noise.strength.Evaluate(0, .5f);
                e.NoiseFrequency = Mathf.Max(0.001f, noise.frequency);
                e.NoiseScrollSpeed = noise.scrollSpeed.Evaluate(0, .5f);
                e.NoiseOctaves = Mathf.Clamp(noise.octaveCount, 1, 3);
                e.NoiseStrengthAxes = noise.separateAxes
                    ? new Vector3(noise.strengthX.Evaluate(0, .5f), noise.strengthY.Evaluate(0, .5f), noise.strengthZ.Evaluate(0, .5f))
                    : Vector3.one;
                e.NoisePositionAmount = noise.positionAmount.Evaluate(0, .5f);
                e.NoiseRotationAmount = noise.rotationAmount.Evaluate(0, .5f);
                e.NoiseSizeAmount = noise.sizeAmount.Evaluate(0, .5f);
            }

            if (system.collision.enabled)
            {
                var col = system.collision;
                e.Collision = ParticleCollision.Scene;
                e.CollisionMask = col.collidesWith;
                e.Bounce = col.bounce.Evaluate(0, .5f);
                e.CollisionDampen = col.dampen.Evaluate(0, .5f);
                e.CollisionLifetimeLoss = col.lifetimeLoss.Evaluate(0, .5f);
                e.CollisionRadiusScale = col.radiusScale;
            }

            if (texture.enabled)
            {
                e.TilesX = Mathf.Max(1, texture.numTilesX);
                e.TilesY = Mathf.Max(1, texture.numTilesY);
                e.FlipbookCycles = Mathf.Max(0.01f, texture.cycleCount);
                e.FlipbookStartFrame = Range(texture.startFrame, 0f);
                e.FlipbookFps = texture.timeMode == ParticleSystemAnimationTimeMode.FPS ? texture.fps : 0f;
                e.FlipbookSingleRow = texture.animation == ParticleSystemAnimationType.SingleRow;
                e.FlipbookRow = texture.rowIndex;
                if (texture.mode != ParticleSystemAnimationMode.Grid)
                    report.Notes.Add(name + ": sprite-list animation requires a grid atlas.");
            }

            if (system.customData.enabled)
            {
                var cd = system.customData;
                if (cd.GetMode(ParticleSystemCustomData.Custom1) == ParticleSystemCustomDataMode.Vector)
                {
                    e.UseCustomData1 = true;
                    e.Custom1X = SampleCurve(cd.GetVector(ParticleSystemCustomData.Custom1, 0), 1f);
                    e.Custom1Y = SampleCurve(cd.GetVector(ParticleSystemCustomData.Custom1, 1), 1f);
                    e.Custom1Z = SampleCurve(cd.GetVector(ParticleSystemCustomData.Custom1, 2), 1f);
                    e.Custom1W = SampleCurve(cd.GetVector(ParticleSystemCustomData.Custom1, 3), 1f);
                }
                if (cd.GetMode(ParticleSystemCustomData.Custom2) == ParticleSystemCustomDataMode.Vector)
                {
                    e.UseCustomData2 = true;
                    e.Custom2X = SampleCurve(cd.GetVector(ParticleSystemCustomData.Custom2, 0), 1f);
                    e.Custom2Y = SampleCurve(cd.GetVector(ParticleSystemCustomData.Custom2, 1), 1f);
                    e.Custom2Z = SampleCurve(cd.GetVector(ParticleSystemCustomData.Custom2, 2), 1f);
                    e.Custom2W = SampleCurve(cd.GetVector(ParticleSystemCustomData.Custom2, 3), 1f);
                }
            }

            if (renderer != null)
            {
                var rendererSo = new SerializedObject(renderer);
                var applyColorSpaceProp = rendererSo.FindProperty("m_ApplyActiveColorSpace");
                e.ApplyActiveColorSpace = applyColorSpaceProp == null || applyColorSpaceProp.boolValue;
                e.RenderParticles = renderer.enabled && renderer.renderMode != ParticleSystemRenderMode.None;
                e.Material = convertMaterials && !string.IsNullOrEmpty(materialDir)
                    ? ConvertMaterial(renderer.sharedMaterial, materialDir, materialCache, report, name)
                    : renderer.sharedMaterial;
                e.Geometry = renderer.renderMode switch
                {
                    ParticleSystemRenderMode.Mesh => ParticleGeometry.Mesh,
                    ParticleSystemRenderMode.Stretch => ParticleGeometry.VelocityBillboard,
                    ParticleSystemRenderMode.HorizontalBillboard => ParticleGeometry.HorizontalBillboard,
                    ParticleSystemRenderMode.VerticalBillboard => ParticleGeometry.VerticalBillboard,
                    _ => ParticleGeometry.Billboard
                };
                if (e.Geometry == ParticleGeometry.Mesh)
                    e.Mesh = renderer.mesh;
                e.PivotOffset = renderer.pivot;
                e.Stretch = renderer.velocityScale;
                e.StretchLengthScale = renderer.lengthScale;
                e.Blend = GuessBlend(renderer);
                e.CastShadows = renderer.shadowCastingMode != ShadowCastingMode.Off;
            }

            if (trails.enabled)
            {
                e.Trail.Mode = trails.mode == ParticleSystemTrailMode.Ribbon ? ParticleTrailMode.Ribbon : ParticleTrailMode.Particle;
                e.Trail.RibbonCount = Mathf.Clamp(trails.ribbonCount, 1, 64);
                e.Trail.DieWithSource = trails.dieWithParticles;
                e.Trail.WorldSpace = trails.worldSpace;
                e.Trail.MinDistance = Mathf.Max(.001f, trails.minVertexDistance);
                e.Trail.Lifetime = Mathf.Max(.001f, e.Lifetime.y * trails.lifetime.Evaluate(0, .5f));
                e.Trail.WidthOverLength = SampleCurve(trails.widthOverTrail, 1);
                e.Trail.ColorOverLength = SampleGradient(trails.colorOverTrail);
                e.Trail.TextureMode = trails.textureMode == ParticleSystemTrailTextureMode.Tile ? TrailTextureMode.Tile : TrailTextureMode.Stretch;
                e.Trail.Material = renderer != null ? renderer.trailMaterial : null;
            }

            if (system.lights.enabled)
                report.Notes.Add(name + ": particle lights module is not mapped.");
            return e;
        }

        private static ParticleBlend GuessBlend(ParticleSystemRenderer renderer)
        {
            if (renderer.sortMode != ParticleSystemSortMode.None)
                return ParticleBlend.SceneSortedAlpha;
            var mat = renderer.sharedMaterial;
            if (mat != null)
            {
                if (mat.IsKeywordEnabled("_ALPHATEST_ON"))
                    return ParticleBlend.AlphaClip;
                if (mat.HasProperty("_DstBlend") && Mathf.Approximately(mat.GetFloat("_DstBlend"), (float)BlendMode.One))
                    return ParticleBlend.Additive;
            }
            return ParticleBlend.Alpha;
        }

        private static Material ConvertMaterial(Material source, string dir, Dictionary<Material, Material> cache,
            MigrationReport report, string emitterName)
        {
            if (source == null) return null;
            if (cache.TryGetValue(source, out var existing)) return existing;
            if (string.Equals(source.GetTag("BrgParticle", false), "True", StringComparison.Ordinal))
                return source;

            var uber = Resources.Load<Shader>("BrgParticle/ParticleUber") ?? Shader.Find("BrgParticle/Uber");
            if (uber == null) return source;

            var mat = new Material(uber) { name = source.name + "_BRG", enableInstancing = true };
            string tex = source.HasProperty("_BaseMap") ? "_BaseMap" : "_MainTex";
            if (source.HasProperty(tex))
            {
                mat.SetTexture("_BaseMap", source.GetTexture(tex));
                mat.SetTextureScale("_BaseMap", source.GetTextureScale(tex));
                mat.SetTextureOffset("_BaseMap", source.GetTextureOffset(tex));
            }
            if (source.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", source.GetColor("_BaseColor"));
            else if (source.HasProperty("_Color")) mat.SetColor("_BaseColor", source.GetColor("_Color"));
            if (source.HasProperty("_EmissionColor") && source.IsKeywordEnabled("_EMISSION"))
                mat.SetColor("_EmissionColor", source.GetColor("_EmissionColor"));
            if (source.HasProperty("_SrcBlend")) mat.SetFloat("_Src", source.GetFloat("_SrcBlend"));
            if (source.HasProperty("_DstBlend")) mat.SetFloat("_Dst", source.GetFloat("_DstBlend"));
            if (source.IsKeywordEnabled("_ALPHATEST_ON"))
            {
                mat.EnableKeyword("_ALPHATEST_ON");
                if (source.HasProperty("_Cutoff")) mat.SetFloat("_Cutoff", source.GetFloat("_Cutoff"));
            }
            if (source.shader != null && source.shader.name.Contains("Lit") && !source.shader.name.Contains("Unlit"))
            {
                mat.SetFloat("_ParticleLit", 1f);
                mat.EnableKeyword("BRGPARTICLE_LIT");
            }

            string matPath = AssetDatabase.GenerateUniqueAssetPath(Path.Combine(dir, source.name + "_BRG.mat").Replace('\\', '/'));
            AssetDatabase.CreateAsset(mat, matPath);
            cache[source] = mat;
            report.Notes.Add($"{emitterName}: converted material '{source.name}' -> '{matPath}' (BrgParticle/Uber).");
            return mat;
        }

        private static void MapBursts(ParticleSystem.EmissionModule emission, ParticleEmitterSettings e, MigrationReport report)
        {
            if (!emission.enabled)
                return;
            var source = new ParticleSystem.Burst[emission.burstCount];
            int count = emission.GetBursts(source);
            var mapped = new List<ParticleBurst>(count);
            for (int i = 0; i < count; i++)
            {
                var burst = source[i];
                var cRange = Range(burst.count, 1f);
                mapped.Add(new ParticleBurst
                {
                    Time = burst.time,
                    Count = Mathf.Max(1, Mathf.RoundToInt(cRange.x)),
                    MaxCount = Mathf.Max(1, Mathf.RoundToInt(cRange.y)),
                    Cycles = burst.cycleCount == 0 ? 256 : Mathf.Clamp(burst.cycleCount, 1, 256),
                    RepeatInterval = burst.repeatInterval,
                    Probability = burst.probability
                });
            }
            e.Bursts = mapped.ToArray();
        }

        private static Vector2 Range(ParticleSystem.MinMaxCurve c, float minimum = float.MinValue)
        {
            float a = Mathf.Max(minimum, c.Evaluate(0, 0)), b = Mathf.Max(minimum, c.Evaluate(0, 1));
            return new Vector2(Mathf.Min(a, b), Mathf.Max(a, b));
        }

        private static AnimationCurve SampleCurve(ParticleSystem.MinMaxCurve source, float multiplier)
        {
            var keys = new Keyframe[17];
            for (int i = 0; i < keys.Length; i++)
            {
                float t = i / (float)(keys.Length - 1);
                keys[i] = new Keyframe(t, source.Evaluate(t, .5f) * multiplier);
            }
            return new AnimationCurve(keys);
        }

        private static Gradient SampleGradient(ParticleSystem.MinMaxGradient source)
        {
            var colors = new GradientColorKey[8];
            var alpha = new GradientAlphaKey[8];
            for (int i = 0; i < colors.Length; i++)
            {
                float time = i / (float)(colors.Length - 1);
                Color color = source.Evaluate(time, .5f);
                colors[i] = new GradientColorKey(color, time);
                alpha[i] = new GradientAlphaKey(color.a, time);
            }
            var result = new Gradient();
            result.SetKeys(colors, alpha);
            return result;
        }
    }
}
