using System;
using UnityEngine;

/// <summary>
/// A game script for <c>AkerMcpEditorChecks</c>: plain C# fields, a nested serializable class and an asset reference —
/// what set_property writes through reflection, with no native setter to mark anything changed on its own.
/// </summary>
public class AkerMcpCheckTarget : MonoBehaviour
{
    [Serializable]
    public class Tuning
    {
        public float jump = 1f;
    }

    public float speed = 1f;
    public Tuning tuning = new Tuning();
    public AkerMcpCheckAsset settings;
    public Transform follow;
}
