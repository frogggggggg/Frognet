using UnityEngine;

/// <summary>
/// LateUpdate step for SimulationTicker, ordered after PredictionManager (1000) and NetMirror (1050) and before
/// UniversalCamera (1200), so views, legs and cameras see one coherent frame.
/// </summary>
[DefaultExecutionOrder(1100)]
public class SimulationTickerLate : MonoBehaviour
{
    void LateUpdate()
    {
        if (TryGetComponent(out SimulationTicker t)) t.Late();
    }
}
