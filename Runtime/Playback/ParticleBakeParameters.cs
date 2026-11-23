using UnityEngine;

namespace BrgParticle
{
    [AddComponentMenu("Effects/BRG Particle Bake Parameters")]
    public sealed class ParticleBakeParameters : MonoBehaviour
    {
        [Min(0)] public float RateMultiplier = 1;
        [Min(0)] public float SizeMultiplier = 1;
        [ColorUsage(true, true)] public Color Tint = Color.white;
    }
}
