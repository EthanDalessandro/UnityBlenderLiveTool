# UnityBlenderLiveTool

Pont local **bidirectionnel** entre **Blender 5.0+** et **Unity 6** sur `127.0.0.1:9876` (basé sur *Blender Unity Live* v0.1.6).

```text
UnityBlenderLiveTool/
├── unity/                      # Package UPM Unity (com.blenderunity.live)
├── blender/blender_unity_live/ # Addon Python Blender 5.0+
└── LICENSE.md
```

## Installation

### Unity (`unity/`)
Dans Unity : **Window → Package Manager → `+` → Add package from git URL…** :
```text
https://github.com/EthanDalessandro/UnityBlenderLiveTool.git?path=/unity
```
*(En dev local : **Add package from disk…** → `unity/package.json`.)*

### Blender (`blender/blender_unity_live/`)
- **Pour installer :** compresser `blender/blender_unity_live` en `.zip` (avec le dossier `blender_unity_live/` à la racine du zip), puis **Edit → Preferences → Add-ons → Install from Disk…**.
- **Pour développer en direct (Windows) :**
  ```cmd
  mklink /J "%APPDATA%\Blender Foundation\Blender\5.2\scripts\addons\blender_unity_live" "C:\Projets Unity\UnityBlenderLiveTool\blender\blender_unity_live"
  ```

## Utilisation

- **Unity :** **Tools → Blender Unity Live** (port par défaut `9876`).
- **Blender :** panneau latéral **N → Unity Live** (inclut une vue d'aperçu caméra Unity dockable/détachable ou en incrustation Vue 3D redimensionnable par les coins et déplaçable par la barre de titre, en JPEG + MSAA + FPS adaptatif jusqu'à `1920 px` / `30 FPS` ; suit la vue `Scene` active d'Unity par défaut, y compris en Mode Prefab, ou se verrouille sur la caméra choisie dans Unity).
- **Mode Prefab Unity :** ouvrir un Prefab en édition (**Prefab Mode**) puis cliquer sur **Lier ce Prefab à Blender** dans **Tools → Blender Unity Live** ; `Ctrl+S` sauvegarde le Prefab et met à jour toutes ses instances.
- Garder la racine liée (`LiveLinkRoot`) à la racine de la scène ou du Prefab Unity avec Position `(0, 0, 0)`, Rotation `(0, 0, 0)` et Scale `(1, 1, 1)`.

## Correctifs inclus

- **Unity 6000.2+ / 6000.5 (`unity/Editor/LiveLinkMeshCache.cs`) :** remplacement de `GetInstanceID()` (`CS0619`) par `EntityId` / `GetEntityId()` (avec fallback `#else`).
- **Stockage Unity (`unity/Editor/LiveLinkAssetStore.cs`) :** regroupement des maillages et matériaux d’une racine liée dans un conteneur `.asset` unique (`Assets/BlenderUnityLiveData/`), purge automatique des sous-assets inutilisés et bouton *Nettoyer les données inutilisées* (avec migration des anciens dossiers) dans **Tools → Blender Unity Live**.
- **Blender Undo/Redo (`blender/blender_unity_live/`) :** utilisation de `session_uid` au lieu de références `Scene`/`Collection` directes (évite `ReferenceError: StructRNA of type Scene has been removed`) et ré-enregistrement du timer au clic sur *Reprendre la liaison*.

## Licence

MIT — voir [LICENSE.md](LICENSE.md).
