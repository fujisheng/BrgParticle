using System.IO;
using UnityEditor;
using UnityEngine;

using BrgParticle;

namespace BrgParticle.Editor.Migration
{
    public sealed class ParticleMigrationWindow : EditorWindow
    {
        private GameObject source;
        private DefaultAsset batchFolder;
        private bool writeJson = true;
        private bool convertMaterials = true;
        private MigrationReport report;
        private string batchSummary;
        private Vector2 scroll;

        [MenuItem("Tools/BRG Particle/Migrate Particle System")]
        public static void Open() => GetWindow<ParticleMigrationWindow>("BRG Particle Migration");

        private void OnGUI()
        {
            EditorGUILayout.LabelField("Single Prefab / GameObject Migration", EditorStyles.boldLabel);
            source = (GameObject)EditorGUILayout.ObjectField("Particle System Source", source, typeof(GameObject), true);
            writeJson = EditorGUILayout.Toggle("Write JSON Report", writeJson);
            convertMaterials = EditorGUILayout.Toggle("Auto-Convert URP Materials to Uber", convertMaterials);

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Analyze"))
                    report = ParticleSystemImporter.Analyze(source);
                if (GUILayout.Button("Convert Copy"))
                {
                    var path = EditorUtility.SaveFilePanelInProject("Save converted effect",
                        source != null ? source.name + " BRG" : "ConvertedEffect", "asset",
                        "Choose an output path inside Assets.");
                    if (!string.IsNullOrEmpty(path))
                    {
                        var options = new ConversionOptions { WriteJsonReport = writeJson, ConvertUrpMaterialsToUber = convertMaterials };
                        var result = ParticleSystemImporter.ConvertCopy(source, path, in options);
                        report = result.Report;
                        if (result.Asset != null)
                            EditorGUIUtility.PingObject(result.Asset);
                    }
                }
            }

            EditorGUILayout.Space(8);
            EditorGUILayout.LabelField("Batch Folder Prefab Migration", EditorStyles.boldLabel);
            batchFolder = (DefaultAsset)EditorGUILayout.ObjectField("Source Folder (Prefabs)", batchFolder, typeof(DefaultAsset), false);
            if (GUILayout.Button("Batch Convert All Particle Prefabs in Folder") && batchFolder != null)
                RunBatchMigration();

            if (!string.IsNullOrEmpty(batchSummary))
                EditorGUILayout.HelpBox(batchSummary, MessageType.Info);

            if (report == null)
                return;
            EditorGUILayout.LabelField($"Emitters: {report.Emitters}   Notes: {report.Notes.Count}", EditorStyles.boldLabel);
            scroll = EditorGUILayout.BeginScrollView(scroll);
            foreach (var note in report.Notes)
                EditorGUILayout.HelpBox(note, MessageType.Info);
            EditorGUILayout.EndScrollView();
        }

        private void RunBatchMigration()
        {
            string folderPath = AssetDatabase.GetAssetPath(batchFolder);
            if (!AssetDatabase.IsValidFolder(folderPath))
            {
                batchSummary = "Select a valid folder inside Assets.";
                return;
            }
            string outDir = folderPath + "/BrgConverted";
            if (!AssetDatabase.IsValidFolder(outDir))
                AssetDatabase.CreateFolder(folderPath, "BrgConverted");

            string[] guids = AssetDatabase.FindAssets("t:Prefab", new[] { folderPath });
            int converted = 0, skipped = 0;
            var options = new ConversionOptions { WriteJsonReport = writeJson, ConvertUrpMaterialsToUber = convertMaterials };
            foreach (var guid in guids)
            {
                string prefabPath = AssetDatabase.GUIDToAssetPath(guid);
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
                if (prefab == null || prefab.GetComponentInChildren<ParticleSystem>(true) == null)
                {
                    skipped++;
                    continue;
                }
                string outAsset = Path.Combine(outDir, prefab.name + "_BRG.asset").Replace('\\', '/');
                var res = ParticleSystemImporter.ConvertCopy(prefab, outAsset, in options);
                if (res.Asset != null) converted++;
            }
            AssetDatabase.SaveAssets();
            batchSummary = $"Batch migration complete: {converted} prefabs converted into '{outDir}', {skipped} skipped.";
        }
    }
}
