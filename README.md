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
- **Pour installer :** choisir `blender/blender_unity_live.zip` via **Edit → Preferences → Add-ons → Install from Disk…**. Pour reconstruire l’archive, compresser le dossier `blender/blender_unity_live/` en le gardant à la racine du ZIP.
- **Pour développer en direct (Windows) :**
  ```cmd
  mklink /J "%APPDATA%\Blender Foundation\Blender\5.2\scripts\addons\blender_unity_live" "C:\Projets Unity\UnityBlenderLiveTool\blender\blender_unity_live"
  ```

## Utilisation

- **Unity :** **Tools → Blender Unity Live** (port par défaut `9876`).
- **Blender :** panneau latéral **N → Unity Live**. L’aperçu en continu suit la vue `Scene` active d’Unity, y compris en Mode Prefab, ou la caméra choisie dans Unity. En cochant **Suivre la vue 3D Blender**, la vue `Scene` Unity suit automatiquement votre point de vue dans Blender en direct (dès qu’aucune caméra fixe n’est verrouillée dans Unity et tant que vous naviguez dans Blender). Il s’affiche dans une fenêtre dockable ou détachable, ou en incrustation redimensionnable et déplaçable dans la Vue 3D.
- **Réglages de l’aperçu :** `640 px` et `60 FPS` par défaut pour une faible latence. Avec l’aperçu actif, les déplacements, rotations et changements d’échelle passent par un flux rapide dédié pendant la manipulation. Le flux local privilégie les pixels RGBA bruts jusqu’à `1 Go/s` (et bascule en JPEG au-delà, jusqu’à `1920 px`). La barre d’en-tête affiche la latence bout-en-bout (`U wait+render+readback | T transport | B blender`). Dans Unity, un bouton **Activer No Throttling dans Unity** est proposé si l’éditeur bride sa fréquence en arrière-plan.
- **Mode Prefab Unity :** ouvrir un Prefab en édition (**Prefab Mode**) puis cliquer sur **Lier ce Prefab à Blender** dans **Tools → Blender Unity Live** ; `Ctrl+S` sauvegarde le Prefab et met à jour toutes ses instances.
- **Parcours sans import automatique surprise :** lors d’une nouvelle connexion ou d’un changement de cible, rien n’est modifié tant que vous n’avez pas choisi **Importer Blender → Unity** ou **Envoyer Unity → Blender** (avec choix **Ajouter (conserver Blender)** ou **Écraser Blender**, et activation automatique de `Read/Write Enabled` sur les modèles Unity dans `Assets/`). Seule une reprise directe d’une session identique reprend automatiquement.
- **Périmètre ciblé (optionnel) :** dans Blender, **Collection synchronisée** limite la synchronisation à une collection et ses sous-collections ; dans Unity, **Cible** accepte aussi bien un groupe parent (synchronise ses enfants) qu’un objet 3D / caméra / lumière individuel (synchronise l’objet et ses enfants). Laisser vide pour conserver le comportement sur toute la racine.
- **Pont matériaux :** les matériaux nommés dans Blender sont automatiquement associés aux assets `Material` uniques correspondants sous `Assets/` (par nom exact). Les matériaux Unity externes assignés sur un objet (ex. shaders personnalisés) sont préservés lors des mises à jour de géométrie depuis Blender.
- **Undo modal (`G` / `R` / `S`) :** l’aperçu reste en direct pendant la manipulation dans Blender, mais l’historique `Ctrl+Z` en Mode Prefab n’enregistre qu’une seule étape lors de la confirmation (et aucune en cas d’annulation avec `Échap` / `ESC`).
- Une importation progressive ne modifie le Prefab qu’après réception de tous ses maillages. Les Prefabs imbriqués restent indépendants, et les caméras Unity existantes restent sur leurs objets. L’aperçu en mode Prefab utilise la vue `Scene` ou une caméra de ce Prefab.
- Sauvegarder le fichier `.blend` après la première liaison pour conserver son identifiant. À la réouverture, Unity reprend la session disponible ou vérifie les deux contenus avant de rétablir la liaison. Si une ancienne liaison ou des modifications hors connexion produisent une divergence, Unity demande de confirmer avant de remplacer les objets synchronisés.
- Garder la racine liée (`LiveLinkRoot`) à la racine de la scène ou du Prefab Unity avec Position `(0, 0, 0)`, Rotation `(0, 0, 0)` et Scale `(1, 1, 1)`.

## Correctifs inclus

- **Unity 6000.2+ / 6000.5 (`unity/Editor/LiveLinkMeshCache.cs`) :** remplacement de `GetInstanceID()` (`CS0619`) par `EntityId` / `GetEntityId()` (avec fallback `#else`).
- **Stockage Unity (`unity/Editor/LiveLinkAssetStore.cs`) :** regroupement des maillages et matériaux d’une racine liée dans un conteneur `.asset` unique (`Assets/BlenderUnityLiveData/`), purge automatique des sous-assets inutilisés et bouton *Nettoyer les données inutilisées* (avec migration des anciens dossiers) dans **Tools → Blender Unity Live**.
- **Blender Undo/Redo (`blender/blender_unity_live/`) :** utilisation de `session_uid` au lieu de références `Scene`/`Collection` directes (évite `ReferenceError: StructRNA of type Scene has been removed`) et ré-enregistrement du timer au clic sur *Reprendre la liaison*.
- **Undo (`Ctrl+Z`) et noms lisibles (`LiveLinkAssetContainer`, `LiveLinkAssetStore`) :** protection des sous-assets de la session active contre la purge Auto Save / `Ctrl+S` (évite les maillages manquants ou matériaux violets après `Ctrl+Z`) et conservation de noms lisibles pour les maillages et matériaux.
- **Pont matériaux bidirectionnel :** auto-liaison par nom avec les `Material` uniques sous `Assets/`, préservation des matériaux Unity externes et conservation du nom source côté Blender (`bul_source_name`).
- **Gestes modaux & hiérarchie Unity :** coalescence des étapes Undo lors des transformations modales en Mode Prefab (`modal`), masquage automatique de `__BUL_Component` (`HideInHierarchy`) et préservation des identifiants sur duplication/réorganisation (`preferredMarker`).
- **Aperçu basse latence (`live_transform`, `LiveLinkPreview`, `preview.py`) :** chemin rapide `live_transform` (dernier état uniquement, sans file d’attente `pending`, avec re-capture bit-à-bit côté Unity et comparaison contre `live_baseline` côté Blender pour garantir l’annulation au clic droit/`Échap` sur `G`/`R`/`S`), pilotage direct de la caméra miroir hors focus, lecture GPU dans le même tick (`WaitForCompletion`), lecture TCP complète sans découpage inter-tick, pré-conversion vers `gpu.types.Buffer` hors `POST_PIXEL`, et affichage des métriques de latence dans l’en-tête.
- **Protection racine de scène → Prefab (`LiveLinkService`) :** détection immédiate dans `ValidateRoot()` si le `LiveLinkRoot` d’une scène devient une instance de Prefab, coupant proprement la synchro avant `SendChanges()` pour éviter toute suppression dans Blender.
- **Robustesse des synchros, de l’aperçu et du transport :** gardes sur collections exclues dans Blender, maillages non-lisibles ou non-triangulés, faces dégénérées/dupliquées, valeurs flottantes non finies, trames > 64 Mio, recyclage des tampons de l’aperçu (`pixelPool`) et gestion propre des déconnexions TCP.

## Licence

Propriétaire gratuite (usage autorisé, vente/modification/redistribution interdites) — voir [LICENSE.md](LICENSE.md).
