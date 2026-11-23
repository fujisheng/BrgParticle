using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

using BrgParticle;
using BrgParticle.Runtime.Simulation;

namespace BrgParticle.Editor.Authoring
{
    public sealed class ParticlePreviewWorld : EditorWindow
    {
        [SerializeField] private ParticleEffectAsset effect;
        [SerializeField] private int seed = 1;
        [SerializeField] private float distance = 8f;
        [SerializeField] private Vector2 orbit = new Vector2(20f, 15f);
        [SerializeField] private bool perspective = true;
        private ParticleWorld world;
        private PreviewRenderUtility preview;
        private bool playing;
        private double time;
        private string diagnostic;

        internal static void Open(ParticleEffectAsset effect)
        {
            var window = GetWindow<ParticlePreviewWorld>("Particle Preview");
            window.effect = effect;
            window.ResetPreview();
        }

        private void OnEnable()
        {
            EditorApplication.update += Tick;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
        }

        private void OnDisable()
        {
            EditorApplication.update -= Tick;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            DisposePreview();
        }

        private void OnPlayModeChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingEditMode || change == PlayModeStateChange.ExitingPlayMode)
                DisposePreview();
        }

        private void DisposePreview()
        {
            world?.Dispose();
            world = null;
            preview?.Cleanup();
            preview = null;
        }

        private void ResetPreview()
        {
            DisposePreview();
            diagnostic = null;
            if (effect == null)
                return;
            if (GraphicsSettings.currentRenderPipeline == null)
            {
                diagnostic = "Preview requires an active URP asset.";
                return;
            }
            if (!EffectCompiler.TryCompile(effect, out _, out var info))
            {
                diagnostic = info.ToString();
                return;
            }
            preview = new PreviewRenderUtility();
            preview.camera.backgroundColor = new Color(.03f, .04f, .06f);
            preview.camera.clearFlags = CameraClearFlags.SolidColor;
            preview.camera.nearClipPlane = 0.05f;
            preview.camera.farClipPlane = 500f;
            UpdateCameraPose();

            world = new ParticleWorld();
            world.RestrictPreview(preview.camera);
            var options = SpawnOptions.At(Vector3.zero, (uint)seed);
            options.Backend = ParticleBackend.Burst;
            world.Spawn(effect, options);
            time = EditorApplication.timeSinceStartup;
            world.Advance(ParticleWorld.FixedDelta);
            Repaint();
        }

        private void UpdateCameraPose()
        {
            if (preview == null) return;
            preview.camera.orthographic = !perspective;
            preview.camera.orthographicSize = distance * 0.45f;
            preview.camera.fieldOfView = 45f;
            Quaternion rot = Quaternion.Euler(orbit.y, orbit.x, 0f);
            preview.camera.transform.position = rot * (Vector3.back * distance);
            preview.camera.transform.rotation = rot;
        }

        private void Tick()
        {
            double now = EditorApplication.timeSinceStartup;
            if (playing && world != null)
            {
                world.Advance((float)Mathf.Clamp((float)(now - time), 0, .05f));
                Repaint();
            }
            time = now;
        }

        private void OnGUI()
        {
            EditorGUI.BeginChangeCheck();
            effect = (ParticleEffectAsset)EditorGUILayout.ObjectField("Effect", effect, typeof(ParticleEffectAsset), false);
            seed = EditorGUILayout.IntField("Seed", seed);
            if (EditorGUI.EndChangeCheck())
                ResetPreview();

            using (new EditorGUILayout.HorizontalScope())
            {
                perspective = GUILayout.Toggle(perspective, "3D Perspective", EditorStyles.miniButton, GUILayout.Width(110));
                distance = EditorGUILayout.Slider("Distance", distance, 0.5f, 50f);
                if (GUILayout.Button("Reset View", EditorStyles.miniButton, GUILayout.Width(80)))
                {
                    orbit = new Vector2(20f, 15f);
                    distance = 8f;
                }
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(playing ? "Pause" : "Play"))
                {
                    if (world == null) ResetPreview();
                    playing = !playing;
                }
                if (GUILayout.Button("Restart"))
                    ResetPreview();
                if (GUILayout.Button("Step"))
                {
                    playing = false;
                    world?.Advance(ParticleWorld.FixedDelta);
                    Repaint();
                }
            }

            if (!string.IsNullOrEmpty(diagnostic))
                EditorGUILayout.HelpBox(diagnostic, MessageType.Info);
            if (world == null || preview == null)
                return;

            var stats = world.GetStats();
            EditorGUILayout.LabelField($"Particles: {stats.ActiveParticles}   Trails: {stats.ActiveTrails}   Spans: {stats.TrailSegments}   DrawGroups: {stats.DrawGroups}");

            var rect = GUILayoutUtility.GetRect(100, 1200, 100, 1200, GUILayout.ExpandHeight(true), GUILayout.ExpandWidth(true));
            HandleOrbitInput(rect);

            if (Event.current.type != EventType.Repaint)
                return;
            UpdateCameraPose();
            preview.BeginPreview(rect, GUIStyle.none);
            preview.Render(true);
            var texture = preview.EndPreview();
            if (texture != null)
                GUI.DrawTexture(rect, texture, ScaleMode.StretchToFill, false);
        }

        private void HandleOrbitInput(Rect rect)
        {
            var e = Event.current;
            if (!rect.Contains(e.mousePosition))
                return;
            if (e.type == EventType.MouseDrag && e.button == 0)
            {
                orbit.x += e.delta.x * 0.5f;
                orbit.y = Mathf.Clamp(orbit.y + e.delta.y * 0.5f, -85f, 85f);
                e.Use();
                Repaint();
            }
            else if (e.type == EventType.ScrollWheel)
            {
                distance = Mathf.Clamp(distance * (1f + e.delta.y * 0.05f), 0.5f, 50f);
                e.Use();
                Repaint();
            }
        }
    }
}
