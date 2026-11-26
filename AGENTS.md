# UnityBlenderLiveTool — Règles du dépôt

## Hygiène & optimisation du code
- Ne laisser aucun code mort, reliquat legacy ou métrique inutilisée après un refactor ; supprimer les surcharges et helpers orphelins dans la même passe.
- Factoriser les garde-fous et dialogues répétés (ex. `LiveLinkService.IsBusy`, `ConfirmAndUnlinkCurrentPrefab`, `IsCanonicalTransform`, `EnsureLinkId`).
- Garder les chemins chauds (synchro TCP, cache de maillage, aperçu caméra) non bloquants sur les threads UI/éditeur, avec budgets bornés et libération explicite des ressources GPU/mémoire.

## Invariants Unity 6 (`unity/`)
- Tout script `.cs` dans `unity/Runtime/` ou `unity/Editor/` doit avoir son `.cs.meta` avec un `guid` hexadécimal de 32 caractères minuscule unique dans tout le dépôt.
- Les assets sérialisables référencés par des scènes ou prefabs (ex. `LiveLinkAssetContainer`) doivent rester dans `unity/Runtime/`, jamais dans `unity/Editor/`.
- Stockage des maillages et matériaux dans un conteneur `.asset` unique par `LiveLinkRoot` via `LiveLinkAssetStore` ; toujours appeler `SaveAssetIfDirty` après ajout/suppression de sous-assets et `LiveLinkMeshCache.SuppressContainerImport` avant sauvegarde pour éviter des relectures en cascade. Ne purger les sous-assets qu'après sauvegarde (`PrefabStage.prefabSaved` / `EditorSceneManager.sceneSaved`) et jamais si le conteneur a une référence directe externe (ex. Prefab dupliqué).
- Mode Prefab (`PrefabStage`) strictement *opt-in* : ne jamais lier ou modifier automatiquement un Prefab ouvert sans `LiveLinkRoot` (et refuser Prefab Variants / Prefabs immuables). Ignorer `PrefabUtility.IsPartOfPrefabInstance` lors de la recherche de racine en Mode Scène, ne pas auto-créer de racine en Scène au retour du Mode Prefab (`suppressSceneAutoConnect`), différer la reprise avec `EditorApplication.delayCall` dans `PrefabStage.prefabStageClosing`, et sauver les conteneurs dans `PrefabStage.prefabSaving`.
- Aperçu caméra (`LiveLinkPreview`) : suivre par défaut la caméra de la `SceneView` active via une caméra miroir cachée (`HideAndDontSave`, `rect = (0,0,1,1)`, `ResetAspect()`) détruite uniquement dans `Release()`. Si MSAA > 1 est utilisé, résoudre via `Graphics.Blit` vers une `RenderTexture` non-MSAA avant `AsyncGPUReadback` (avec repli vers `msaaSamples = 1` si le SRP le refuse), et passer les octets `AsyncGPUReadback` / `ReadPixels` directement à `ImageConversion.EncodeArrayToJPG` sans inversion verticale manuelle.

## Invariants Blender 5.0+ (`blender/blender_unity_live/`)
- Ne jamais conserver de références directes à `Scene` ou `Collection` à travers Undo/Redo : identifier par `session_uid`.
- Utiliser le shader `"UNIFORM_COLOR"` (jamais `"2D_UNIFORM_COLOR"` supprimé depuis Blender 4.0), restaurer `gpu.state.blend_set` et `cursor_modal_restore()`, et itérer `window_manager.windows` pour supporter les fenêtres détachées.
- Ne jamais muter `bpy.data.images` (`new`/`pack`/`reload`) dans un callback `POST_PIXEL` : préparer `.BUL_PreviewFrame` dans `receive()` et n'appeler que `gpu.texture.from_image()` au dessin. Nettoyer `.BUL_PreviewFrame` et invalider la texture GPU dans `save_pre`, `undo_post`, `clear()` et `shutdown()`.
- Dans les keymaps modaux de la Vue 3D (`head=True`), retourner `{"PASS_THROUGH"}` immédiatement hors des zones d'interaction dédiées.
