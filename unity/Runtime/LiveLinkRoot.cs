using UnityEngine;

namespace BlenderUnityLive
{
    [DisallowMultipleComponent]
    [AddComponentMenu("Blender Unity Live/Racine liée")]
    public sealed class LiveLinkRoot : MonoBehaviour
    {
        [HideInInspector] public string linkId;
        [HideInInspector] public string sourceSceneId;
        [HideInInspector] public string prefabAssetGuid;
        [HideInInspector] public string prefabContainerId;
        [HideInInspector] public Transform syncScope;
    }
}
