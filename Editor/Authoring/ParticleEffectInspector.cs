using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

using BrgParticle;
using BrgParticle.Runtime.Simulation;
using BrgParticle.Editor.Baking;

namespace BrgParticle.Editor.Authoring
{
    [CustomEditor(typeof(ParticleEffectAsset))]
    public sealed class ParticleEffectInspector : UnityEditor.Editor
    {
        private readonly Dictionary<string, bool> foldouts = new Dictionary<string, bool>();
        private float duration = 2;
        private int frameRate = 30;
        private int seed = 1;
        private bool loop;
        private AnimationClip clip;
        private GameObject hierarchy;
        private string diagnostic;
        private MessageType messageType;

        private bool Foldout(string key, string label, bool defaultOpen = false)
        {
            if (!foldouts.TryGetValue(key, out bool open))
                open = defaultOpen;
            open = EditorGUILayout.Foldout(open, label, true, EditorStyles.foldoutHeader);
            foldouts[key] = open;
            return open;
        }

        private bool ToggleFoldout(string key, string label, SerializedProperty toggleProp)
        {
            if (!foldouts.TryGetValue(key, out bool open))
                open = toggleProp.boolValue;
            using (new EditorGUILayout.HorizontalScope())
            {
                toggleProp.boolValue = EditorGUILayout.ToggleLeft("", toggleProp.boolValue, GUILayout.Width(18));
                open = EditorGUILayout.Foldout(open, label, true, EditorStyles.foldoutHeader);
            }
            foldouts[key] = open;
            return open && toggleProp.boolValue;
        }

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            var effect = (ParticleEffectAsset)target;
            var emittersProp = serializedObject.FindProperty("Emitters");

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Validate"))
                {
                    bool valid = EffectCompiler.TryCompile(effect, out _, out var report);
                    diagnostic = valid ? "Effect settings are valid." : report.ToString();
                    messageType = valid ? MessageType.Info : MessageType.Error;
                }
                if (GUILayout.Button("Open 3D Preview"))
                    ParticlePreviewWorld.Open(effect);
                if (GUILayout.Button("Create Uber Material"))
                    CreateUberMaterial();
            }

            EditorGUILayout.Space(4);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField($"Emitters ({emittersProp.arraySize})", EditorStyles.boldLabel);
                if (GUILayout.Button("+ Add Emitter", GUILayout.Width(110)))
                {
                    int idx = emittersProp.arraySize;
                    emittersProp.InsertArrayElementAtIndex(idx);
                    var added = emittersProp.GetArrayElementAtIndex(idx);
                    added.FindPropertyRelative("Name").stringValue = $"Emitter {idx}";
                }
            }

            for (int i = 0; i < emittersProp.arraySize; i++)
            {
                var elem = emittersProp.GetArrayElementAtIndex(i);
                string emitterName = elem.FindPropertyRelative("Name").stringValue;
                if (string.IsNullOrEmpty(emitterName)) emitterName = $"Emitter {i}";

                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                using (new EditorGUILayout.HorizontalScope())
                {
                    bool open = Foldout($"e_{i}", $"[{i}] {emitterName}", i == 0);
                    if (emittersProp.arraySize > 1 && GUILayout.Button("×", GUILayout.Width(24)))
                    {
                        emittersProp.DeleteArrayElementAtIndex(i);
                        EditorGUILayout.EndVertical();
                        break;
                    }
                    if (!open)
                    {
                        EditorGUILayout.EndVertical();
                        continue;
                    }
                }

                EditorGUI.indentLevel++;
                DrawEmitterModules(i, elem);
                EditorGUI.indentLevel--;
                EditorGUILayout.EndVertical();
                EditorGUILayout.Space(2);
            }

            serializedObject.ApplyModifiedProperties();

            EditorGUILayout.Space(6);
            if (Foldout("bake", "Offline Bake (GPU Quantized Playback)", false))
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                duration = EditorGUILayout.FloatField("Duration", duration);
                frameRate = EditorGUILayout.IntPopup("Samples per second", frameRate,
                    new[] { "10", "12", "15", "20", "30", "60" }, new[] { 10, 12, 15, 20, 30, 60 });
                seed = EditorGUILayout.IntField("Seed", seed);
                loop = EditorGUILayout.Toggle("Loop", loop);
                clip = (AnimationClip)EditorGUILayout.ObjectField("Transform & module animation", clip, typeof(AnimationClip), false);
                hierarchy = (GameObject)EditorGUILayout.ObjectField("Reference hierarchy", hierarchy, typeof(GameObject), true);
                if (GUILayout.Button("Bake Effect Asset"))
                {
                    var path = EditorUtility.SaveFilePanelInProject("Save baked effect", effect.name + " Baked", "asset",
                        "Choose a location for the playback asset.");
                    if (!string.IsNullOrEmpty(path))
                    {
                        var options = BakeOptions.Default;
                        options.Duration = duration; options.FramesPerSecond = frameRate;
                        options.Seed = (uint)seed; options.Loop = loop; options.Animation = clip;
                        options.ReferenceHierarchy = hierarchy;
                        var result = ParticleBaker.Bake(effect, options);
                        if (result.Succeeded)
                        {
                            AssetDatabase.CreateAsset(result.Asset, AssetDatabase.GenerateUniqueAssetPath(path));
                            AssetDatabase.SaveAssets();
                            EditorGUIUtility.PingObject(result.Asset);
                            string mode = result.Asset.SupportsGpuPlayback ? "GPU-Resident Quantized" : "CPU/Trail";
                            diagnostic = $"{result.Asset.FrameCount} frames ({mode}), {result.Asset.EstimatedBytes / 1024f:F1} KiB.";
                            messageType = MessageType.Info;
                        }
                        else
                        {
                            diagnostic = result.Error;
                            messageType = MessageType.Error;
                        }
                    }
                }
                EditorGUILayout.EndVertical();
            }

            if (!string.IsNullOrEmpty(diagnostic))
                EditorGUILayout.HelpBox(diagnostic, messageType);
        }

        private void DrawEmitterModules(int i, SerializedProperty e)
        {
            if (Foldout($"main_{i}", "Main", true))
            {
                Prop(e, "Name"); Prop(e, "AnimationPath");
                Prop(e, "Space"); Prop(e, "ScalingMode");
                Prop(e, "Offset"); Prop(e, "Rotation");
                Prop(e, "Duration"); Prop(e, "StartDelay");
                Prop(e, "Loop"); Prop(e, "Prewarm"); Prop(e, "OnlySubEmitter");
                Prop(e, "MaxParticles"); Prop(e, "Priority");
                Prop(e, "Lifetime"); Prop(e, "Speed");
                Prop(e, "Size");
                Prop(e, "Use3DStartSize");
                if (e.FindPropertyRelative("Use3DStartSize").boolValue) { Prop(e, "StartSize3DMin"); Prop(e, "StartSize3DMax"); }
                Prop(e, "Angle");
                Prop(e, "Use3DStartRotation");
                if (e.FindPropertyRelative("Use3DStartRotation").boolValue) { Prop(e, "StartRotation3DMin"); Prop(e, "StartRotation3DMax"); }
                Prop(e, "StartColor");
                Prop(e, "UseRandomStartColor");
                if (e.FindPropertyRelative("UseRandomStartColor").boolValue) Prop(e, "StartColorMax");
                Prop(e, "Force"); Prop(e, "GravityModifier"); Prop(e, "Drag");
            }

            if (Foldout($"emit_{i}", "Emission"))
            {
                Prop(e, "Rate"); Prop(e, "RateOverDistance"); Prop(e, "Bursts", true);
            }

            if (Foldout($"shape_{i}", "Shape"))
            {
                Prop(e, "Shape"); Prop(e, "ShapeEmitFrom"); Prop(e, "ShapeSize");
                Prop(e, "ShapeRadius"); Prop(e, "ShapeLength"); Prop(e, "DonutRadius");
                Prop(e, "ShapeArc"); Prop(e, "ConeAngle");
                Prop(e, "AlignToDirection"); Prop(e, "RandomizeDirection"); Prop(e, "EmissionMesh");
            }

            if (ToggleFoldout($"vel_{i}", "Velocity Over Lifetime", e.FindPropertyRelative("UseVelocityOverLifetimeModule")))
            {
                Prop(e, "VelocitySpace");
                Prop(e, "VelocityLinearX"); Prop(e, "VelocityLinearY"); Prop(e, "VelocityLinearZ");
                Prop(e, "VelocityOrbital"); Prop(e, "VelocityRadial");
            }

            if (ToggleFoldout($"lim_{i}", "Limit Velocity Over Lifetime", e.FindPropertyRelative("UseLimitVelocity")))
            {
                Prop(e, "UseSeparateLimitAxes");
                if (e.FindPropertyRelative("UseSeparateLimitAxes").boolValue) Prop(e, "SpeedLimit3D");
                else Prop(e, "SpeedLimit");
                Prop(e, "LimitDampen");
            }

            if (ToggleFoldout($"inh_{i}", "Inherit Velocity", e.FindPropertyRelative("UseInheritVelocity")))
            {
                Prop(e, "InheritVelocityMode"); Prop(e, "InheritVelocityMultiplier");
            }

            if (ToggleFoldout($"frc_{i}", "Force Over Lifetime", e.FindPropertyRelative("UseForceOverLifetime")))
            {
                Prop(e, "ForceSpace");
                Prop(e, "ForceCurveX"); Prop(e, "ForceCurveY"); Prop(e, "ForceCurveZ");
            }

            if (Foldout($"curves_{i}", "Color / Size / Rotation & By Speed"))
            {
                Prop(e, "VelocityOverLifetime");
                Prop(e, "ColorOverLifetime");
                Prop(e, "SizeOverLifetime");
                Prop(e, "Use3DSizeOverLifetime");
                if (e.FindPropertyRelative("Use3DSizeOverLifetime").boolValue)
                {
                    Prop(e, "SizeOverLifetimeX"); Prop(e, "SizeOverLifetimeY"); Prop(e, "SizeOverLifetimeZ");
                }
                Prop(e, "UseAngularVelocity");
                Prop(e, "RotationOverLifetime");
                Prop(e, "Use3DRotationOverLifetime");
                if (e.FindPropertyRelative("Use3DRotationOverLifetime").boolValue)
                {
                    Prop(e, "RotationOverLifetimeX"); Prop(e, "RotationOverLifetimeY"); Prop(e, "RotationOverLifetimeZ");
                }
                Prop(e, "UseColorBySpeed");
                if (e.FindPropertyRelative("UseColorBySpeed").boolValue) { Prop(e, "ColorBySpeed"); Prop(e, "ColorBySpeedRange"); }
                Prop(e, "UseSizeBySpeed");
                if (e.FindPropertyRelative("UseSizeBySpeed").boolValue) { Prop(e, "SizeBySpeed"); Prop(e, "SizeBySpeedRange"); }
            }

            if (Foldout($"noise_{i}", "Noise (3D Simplex / Curl)"))
            {
                Prop(e, "Noise"); Prop(e, "NoiseFrequency"); Prop(e, "NoiseScrollSpeed");
                Prop(e, "NoiseOctaves"); Prop(e, "NoiseCurl"); Prop(e, "NoiseStrengthAxes");
                Prop(e, "NoisePositionAmount"); Prop(e, "NoiseRotationAmount"); Prop(e, "NoiseSizeAmount");
            }

            if (Foldout($"tex_{i}", "Texture Sheet Animation"))
            {
                Prop(e, "TilesX"); Prop(e, "TilesY"); Prop(e, "FlipbookCycles");
                Prop(e, "FlipbookStartFrame"); Prop(e, "FlipbookFps"); Prop(e, "FlipbookBlending");
                Prop(e, "FlipbookSingleRow");
                if (e.FindPropertyRelative("FlipbookSingleRow").boolValue) Prop(e, "FlipbookRow");
            }

            if (Foldout($"col_{i}", "Collision"))
            {
                Prop(e, "Collision"); Prop(e, "CollisionCenter"); Prop(e, "CollisionSize");
                Prop(e, "CollisionMask"); Prop(e, "Bounce"); Prop(e, "CollisionDampen");
                Prop(e, "CollisionLifetimeLoss"); Prop(e, "CollisionRadiusScale"); Prop(e, "KillOnCollide");
            }

            if (Foldout($"sub_{i}", "Sub-Emitters"))
                Prop(e, "SubEmitters", true);

            if (Foldout($"trail_{i}", "Trails & Ribbon"))
                Prop(e, "Trail", true);

            if (Foldout($"custom_{i}", "Custom Data (HLSL / Uber Shader)"))
            {
                Prop(e, "UseCustomData1");
                if (e.FindPropertyRelative("UseCustomData1").boolValue)
                {
                    Prop(e, "Custom1X"); Prop(e, "Custom1Y"); Prop(e, "Custom1Z"); Prop(e, "Custom1W");
                }
                Prop(e, "UseCustomData2");
                if (e.FindPropertyRelative("UseCustomData2").boolValue)
                {
                    Prop(e, "Custom2X"); Prop(e, "Custom2Y"); Prop(e, "Custom2Z"); Prop(e, "Custom2W");
                }
            }

            if (Foldout($"rend_{i}", "Renderer", true))
            {
                Prop(e, "Geometry"); Prop(e, "Blend"); Prop(e, "AdditiveBeforeOit");
                Prop(e, "Material"); Prop(e, "Mesh"); Prop(e, "SubMesh");
                Prop(e, "UseTightQuad"); Prop(e, "PivotOffset"); Prop(e, "Axis");
                Prop(e, "Stretch"); Prop(e, "StretchLengthScale");
                Prop(e, "SoftDistance"); Prop(e, "Lit"); Prop(e, "CastShadows");
                Prop(e, "Layer"); Prop(e, "RendererPriority");
            }
        }

        private static void Prop(SerializedProperty parent, string name, bool includeChildren = false)
        {
            var p = parent.FindPropertyRelative(name);
            if (p != null)
                EditorGUILayout.PropertyField(p, includeChildren);
        }

        private static void CreateUberMaterial()
        {
            var shader = Resources.Load<Shader>("BrgParticle/ParticleUber") ?? Shader.Find("BrgParticle/Uber");
            if (shader == null)
            {
                Debug.LogError("Could not find BrgParticle/Uber shader.");
                return;
            }
            var path = EditorUtility.SaveFilePanelInProject("Create BRG Particle Uber Material", "NewBrgParticle", "mat",
                "Choose where to save the BRG Uber particle material.");
            if (string.IsNullOrEmpty(path))
                return;
            var mat = new Material(shader) { enableInstancing = true };
            AssetDatabase.CreateAsset(mat, AssetDatabase.GenerateUniqueAssetPath(path));
            AssetDatabase.SaveAssets();
            EditorGUIUtility.PingObject(mat);
            Selection.activeObject = mat;
        }
    }
}
