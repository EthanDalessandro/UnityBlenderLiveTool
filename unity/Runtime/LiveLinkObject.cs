using UnityEngine;

namespace BlenderUnityLive
{
    [DisallowMultipleComponent]
    [AddComponentMenu("")]
    public sealed class LiveLinkObject : MonoBehaviour
    {
        [HideInInspector] public string id;
    }
}
