using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace BlenderUnityLive
{
    public sealed class LiveLinkAssetContainer : ScriptableObject
    {
        [Serializable]
        public struct AssetEntry
        {
            public string key;
            public Object asset;
        }

        [HideInInspector] public string linkId;
        [HideInInspector] public List<AssetEntry> entries = new List<AssetEntry>();
    }
}
