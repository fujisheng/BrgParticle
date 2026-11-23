using System;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

using BrgParticle;
using BrgParticle.Editor.Migration;

namespace BrgParticle.Tests
{
    public sealed class ParticleMigrationTests
    {
        [Test]
        public void AnalyzeAndConvertPreserveSource()
        {
            var source = new GameObject("Migration Source");
            var system = source.AddComponent<ParticleSystem>();
            var main = system.main;
            main.maxParticles = 75;
            main.startLifetime = new ParticleSystem.MinMaxCurve(.2f, .5f);
            var trails = system.trails;
            trails.enabled = true;
            trails.mode = ParticleSystemTrailMode.Ribbon;
            trails.ribbonCount = 3;
            string outputPath = "Assets/Test-Converted-" + Guid.NewGuid().ToString("N") + ".asset";
            try
            {
                int before = AssetDatabase.GetAllAssetPaths().Length;
                var report = ParticleSystemImporter.Analyze(source);
                Assert.That(report.Emitters, Is.EqualTo(1));
                Assert.That(AssetDatabase.GetAllAssetPaths().Length, Is.EqualTo(before));
                var converted = ParticleSystemImporter.ConvertCopy(source, outputPath, default);
                Assert.IsNotNull(converted.Asset);
                Assert.That(converted.Asset.Emitters[0].MaxParticles, Is.EqualTo(75));
                Assert.That(converted.Asset.Emitters[0].Lifetime, Is.EqualTo(new Vector2(.2f, .5f)));
                Assert.That(converted.Asset.Emitters[0].Trail.Mode, Is.EqualTo(ParticleTrailMode.Ribbon));
                Assert.That(converted.Asset.Emitters[0].Trail.RibbonCount, Is.EqualTo(3));
                Assert.That(system.main.maxParticles, Is.EqualTo(75));
                Assert.That(system.trails.mode, Is.EqualTo(ParticleSystemTrailMode.Ribbon));
            }
            finally
            {
                AssetDatabase.DeleteAsset(outputPath);
                Object.DestroyImmediate(source);
            }
        }
    }
}
