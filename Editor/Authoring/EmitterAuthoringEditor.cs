using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

using BrgParticle;

namespace BrgParticle.Editor.Authoring
{
    [CustomEditor(typeof(EmitterAuthoring))]
    public sealed class EmitterAuthoringEditor : UnityEditor.Editor
    {
        private ParticleWorld previewWorld;
        private EffectHandle previewHandle;
        private bool playing;
        private double lastTick;

        private void OnEnable()
        {
            EditorApplication.update += OnEditorUpdate;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
        }

        private void OnDisable()
        {
            EditorApplication.update -= OnEditorUpdate;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            StopPreview();
        }

        private void OnPlayModeChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingEditMode || change == PlayModeStateChange.EnteredPlayMode)
                StopPreview();
        }

        private void StartPreview(EmitterAuthoring authoring)
        {
            StopPreview();
            if (Application.isPlaying || GraphicsSettings.currentRenderPipeline == null)
                return;
            if (authoring.Effect == null && authoring.BakedEffect == null)
                return;
            previewWorld = new ParticleWorld();
            var options = new SpawnOptions
            {
                Matrix = authoring.transform.localToWorldMatrix,
                Follow = authoring.transform,
                CustomSpace = authoring.CustomSpace,
                Seed = authoring.Seed,
                Backend = ParticleBackend.Burst
            };
            previewHandle = authoring.BakedEffect != null
                ? previewWorld.Spawn(authoring.BakedEffect, options)
                : previewWorld.Spawn(authoring.Effect, options);
            playing = previewHandle.IsValid;
            lastTick = EditorApplication.timeSinceStartup;
            previewWorld.Advance(ParticleWorld.FixedDelta);
            SceneView.RepaintAll();
        }

        private void StopPreview()
        {
            playing = false;
            previewHandle = default;
            previewWorld?.Dispose();
            previewWorld = null;
        }

        private void OnEditorUpdate()
        {
            double now = EditorApplication.timeSinceStartup;
            if (playing && previewWorld != null && !Application.isPlaying)
            {
                float dt = Mathf.Clamp((float)(now - lastTick), 0f, 0.05f);
                previewWorld.Advance(dt);
                SceneView.RepaintAll();
            }
            lastTick = now;
        }

        public override void OnInspectorGUI()
        {
            DrawDefaultInspector();
            var authoring = (EmitterAuthoring)target;
            if (Application.isPlaying)
                return;
            EditorGUILayout.Space(4);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(playing ? "Pause Scene Preview" : "Play Scene Preview"))
                {
                    if (previewWorld == null) StartPreview(authoring);
                    else playing = !playing;
                }
                if (GUILayout.Button("Restart"))
                    StartPreview(authoring);
                if (GUILayout.Button("Stop"))
                    StopPreview();
            }
        }

        private void OnSceneGUI()
        {
            var authoring = (EmitterAuthoring)target;
            if (authoring.Effect != null && authoring.Effect.Emitters != null)
                DrawShapeAndColliderGizmos(authoring.transform, authoring.Effect);

            if (Application.isPlaying)
                return;

            // Floating SceneView playback overlay (similar to Shuriken / Infinity)
            Handles.BeginGUI();
            var rect = new Rect(12, 12, 270, previewWorld != null ? 72 : 48);
            GUILayout.BeginArea(rect, "BRG Particle Preview", GUI.skin.window);
            using (new GUILayout.HorizontalScope())
            {
                if (GUILayout.Button(playing ? "Pause" : "Play"))
                {
                    if (previewWorld == null) StartPreview(authoring);
                    else playing = !playing;
                }
                if (GUILayout.Button("Restart"))
                    StartPreview(authoring);
                if (GUILayout.Button("Step"))
                {
                    if (previewWorld == null) StartPreview(authoring);
                    playing = false;
                    previewWorld?.Advance(ParticleWorld.FixedDelta);
                    SceneView.RepaintAll();
                }
                if (GUILayout.Button("Stop"))
                    StopPreview();
            }
            if (previewWorld != null)
            {
                var stats = previewWorld.GetStats();
                GUILayout.Label($"Particles: {stats.ActiveParticles}  Trails: {stats.ActiveTrails}  Groups: {stats.DrawGroups}");
            }
            GUILayout.EndArea();
            Handles.EndGUI();
        }

        private static void DrawShapeAndColliderGizmos(Transform root, ParticleEffectAsset effect)
        {
            var prevMatrix = Handles.matrix;
            var prevColor = Handles.color;

            foreach (var e in effect.Emitters)
            {
                if (e == null) continue;
                var localMtx = root.localToWorldMatrix * Matrix4x4.TRS(e.Offset, Quaternion.Euler(e.Rotation), Vector3.one);
                Handles.matrix = localMtx;
                Handles.color = new Color(0.25f, 0.85f, 1f, 0.85f);

                switch (e.Shape)
                {
                    case EmissionShape.Box:
                        Handles.DrawWireCube(Vector3.zero, e.ShapeSize);
                        break;
                    case EmissionShape.Sphere:
                    case EmissionShape.Hemisphere:
                        float r = Mathf.Max(e.ShapeSize.x, Mathf.Max(e.ShapeSize.y, e.ShapeSize.z)) * 0.5f;
                        Handles.DrawWireDisc(Vector3.zero, Vector3.up, r);
                        Handles.DrawWireDisc(Vector3.zero, Vector3.right, r);
                        Handles.DrawWireDisc(Vector3.zero, Vector3.forward, r);
                        break;
                    case EmissionShape.Cone:
                    {
                        float baseR = e.ShapeRadius;
                        float len = e.ShapeLength > 0 ? e.ShapeLength : 1.5f;
                        float topR = baseR + Mathf.Tan(e.ConeAngle * Mathf.Deg2Rad) * len;
                        if (baseR > 0) Handles.DrawWireDisc(Vector3.zero, Vector3.up, baseR);
                        Handles.DrawWireDisc(Vector3.up * len, Vector3.up, topR);
                        Handles.DrawLine(new Vector3(baseR, 0, 0), new Vector3(topR, len, 0));
                        Handles.DrawLine(new Vector3(-baseR, 0, 0), new Vector3(-topR, len, 0));
                        Handles.DrawLine(new Vector3(0, 0, baseR), new Vector3(0, len, topR));
                        Handles.DrawLine(new Vector3(0, 0, -baseR), new Vector3(0, len, -topR));
                        break;
                    }
                    case EmissionShape.Circle:
                    {
                        float circleR = e.ShapeRadius > 0 ? e.ShapeRadius : e.ShapeSize.x * 0.5f;
                        Handles.DrawWireArc(Vector3.zero, Vector3.up, Vector3.right, e.ShapeArc > 0 ? e.ShapeArc : 360f, circleR);
                        break;
                    }
                    case EmissionShape.Edge:
                        Handles.DrawLine(Vector3.left * (e.ShapeSize.x * 0.5f), Vector3.right * (e.ShapeSize.x * 0.5f));
                        break;
                    case EmissionShape.Donut:
                    {
                        float major = e.ShapeRadius > 0 ? e.ShapeRadius : e.ShapeSize.x * 0.5f;
                        float minor = e.DonutRadius;
                        Handles.DrawWireDisc(Vector3.zero, Vector3.up, major);
                        Handles.DrawWireDisc(Vector3.zero, Vector3.up, major + minor);
                        Handles.DrawWireDisc(Vector3.zero, Vector3.up, Mathf.Max(0, major - minor));
                        break;
                    }
                }

                // Draw analytic collision gizmos in orange
                if (e.Collision == ParticleCollision.Plane || e.Collision == ParticleCollision.Sphere || e.Collision == ParticleCollision.Box)
                {
                    Handles.matrix = e.Space == ParticleSpace.World ? Matrix4x4.identity : localMtx;
                    Handles.color = new Color(1f, 0.55f, 0.1f, 0.85f);
                    if (e.Collision == ParticleCollision.Sphere)
                    {
                        float cr = Mathf.Abs(e.CollisionSize.x);
                        Handles.DrawWireDisc(e.CollisionCenter, Vector3.up, cr);
                        Handles.DrawWireDisc(e.CollisionCenter, Vector3.right, cr);
                        Handles.DrawWireDisc(e.CollisionCenter, Vector3.forward, cr);
                    }
                    else if (e.Collision == ParticleCollision.Box)
                    {
                        Handles.DrawWireCube(e.CollisionCenter, e.CollisionSize);
                    }
                    else if (e.Collision == ParticleCollision.Plane)
                    {
                        Vector3 n = e.CollisionSize.sqrMagnitude > 1e-6f ? e.CollisionSize.normalized : Vector3.up;
                        Handles.DrawWireDisc(e.CollisionCenter, n, 1.5f);
                        Handles.DrawLine(e.CollisionCenter, e.CollisionCenter + n * 0.75f);
                    }
                }
            }

            Handles.matrix = prevMatrix;
            Handles.color = prevColor;
        }
    }
}
