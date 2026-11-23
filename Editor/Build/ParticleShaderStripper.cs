using System.Collections.Generic;
using UnityEditor.Build;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace BrgParticle.Editor.Build
{
    internal sealed class ParticleShaderStripper : IPreprocessShaders
    {
        private static readonly ShaderKeyword MainShadows = new ShaderKeyword("_MAIN_LIGHT_SHADOWS");
        private static readonly ShaderKeyword MainShadowsCascade = new ShaderKeyword("_MAIN_LIGHT_SHADOWS_CASCADE");
        private static readonly ShaderKeyword MainShadowsScreen = new ShaderKeyword("_MAIN_LIGHT_SHADOWS_SCREEN");
        private static readonly ShaderKeyword AdditionalLights = new ShaderKeyword("_ADDITIONAL_LIGHTS");

        public int callbackOrder => 10;

        public void OnProcessShader(Shader shader, ShaderSnippetData snippet, IList<ShaderCompilerData> data)
        {
            if (shader == null || !shader.name.StartsWith("BrgParticle/", System.StringComparison.Ordinal) || data.Count == 0)
                return;

            // Local keywords MUST be resolved against the shader's local keyword space.
            var compactKw = new ShaderKeyword(shader, "BRGPARTICLE_COMPACT_BILLBOARD");
            var stripKw = new ShaderKeyword(shader, "BRGPARTICLE_TRAIL_STRIP");
            var flipbookKw = new ShaderKeyword(shader, "_FLIPBOOKBLENDING_ON");
            var softKw = new ShaderKeyword(shader, "_SOFTPARTICLES_ON");
            var litKw = new ShaderKeyword(shader, "BRGPARTICLE_LIT");

            // Check whether at least one unlit variant with all global lighting keywords OFF survived earlier URP strippers.
            // If URP stripped the OFF variants (e.g., AdditionalLights = PerPixel without KeepOffVariants),
            // we MUST NOT strip the remaining ON variants for unlit passes.
            bool hasNoLightOffVariant = false;
            for (int i = 0; i < data.Count; i++)
            {
                var set = data[i].shaderKeywordSet;
                if (!set.IsEnabled(litKw) && !HasAnyLightingKeyword(in set))
                {
                    hasNoLightOffVariant = true;
                    break;
                }
            }

            for (int i = data.Count - 1; i >= 0; i--)
            {
                var set = data[i].shaderKeywordSet;
                bool isCompact = set.IsEnabled(compactKw);
                bool isStrip = set.IsEnabled(stripKw);
                bool isLit = set.IsEnabled(litKw);

                // Compact billboard never combines with flipbook blending, soft fade, or lighting.
                if (isCompact && (set.IsEnabled(flipbookKw) || set.IsEnabled(softKw) || isLit))
                {
                    data.RemoveAt(i);
                    continue;
                }
                // Trail strips never use flipbook blending or lighting.
                if (isStrip && (set.IsEnabled(flipbookKw) || isLit))
                {
                    data.RemoveAt(i);
                    continue;
                }
                // Strip URP lighting/shadow variants when BRGPARTICLE_LIT is disabled, only if the OFF variant survived.
                if (!isLit && hasNoLightOffVariant && HasAnyLightingKeyword(in set))
                {
                    data.RemoveAt(i);
                }
            }
        }

        private static bool HasAnyLightingKeyword(in ShaderKeywordSet set) =>
            set.IsEnabled(MainShadows) || set.IsEnabled(MainShadowsCascade) ||
            set.IsEnabled(MainShadowsScreen) || set.IsEnabled(AdditionalLights);
    }
}
