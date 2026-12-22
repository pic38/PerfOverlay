# PerfOverlay

Overlay de performances **discret et toujours visible** pour Windows : FPS avec graphique, CPU, GPU, températures, VRAM et RAM, dans une petite barre semi-transparente.

![Aperçu de PerfOverlay](docs/apercu.png)

*English summary [below](#english).*

## Fonctions

- **FPS** de la fenêtre au premier plan, avec un graphique des 30 dernières secondes : une courbe (ou des barres) **verte** en temps normal, **rouge** pendant les chutes et les saccades
- **CPU** : utilisation et fréquence
- **GPU** : utilisation, **température** (cartes AMD) et mémoire vidéo utilisée / totale
- **RAM** utilisée / totale
- Toujours au premier plan, **la souris passe au travers**, absent de la barre des tâches et d'Alt+Tab
- 12 positions prédéfinies, ou n'importe où à la souris
- 4 tailles, adaptation automatique à la mise à l'échelle de Windows
- Très léger : environ 40 Mo de mémoire, utilisation processeur quasi nulle
- Aucune injection dans les jeux, aucune connexion Internet

## Installation

1. Téléchargez `PerfOverlay-1.0.0.zip` dans la section **Releases**, puis décompressez-le où vous voulez.
2. Lancez `PerfOverlay.exe`. La barre apparaît en haut à droite de l'écran.
3. Au premier lancement, Windows peut afficher « Windows a protégé votre ordinateur » : le programme n'est pas signé numériquement (un certificat coûte cher pour un petit projet gratuit). Cliquez sur **Informations complémentaires**, puis sur **Exécuter quand même**. Le code source complet est dans ce dépôt si vous préférez le compiler vous-même.

Il faut Windows 10 ou 11 (64 bits). .NET Framework 4, déjà présent sur Windows, suffit.

## Utilisation

Tout se règle par un **clic droit sur l'icône** de PerfOverlay près de l'horloge :

| Menu | Rôle |
|---|---|
| Afficher / masquer | Cache ou affiche la barre (aussi **Ctrl+Maj+F12**, ou double-clic sur l'icône) |
| Position | 12 positions, ou **Déplacer à la souris** (**Ctrl+Maj+F11**) : attrapez la barre, posez-la, elle se verrouille au lâcher |
| Graphique FPS | Courbe ou barres |
| Taille | Petite, normale, grande, très grande |
| Lancer au démarrage de Windows | Démarrage automatique à l'ouverture de session |
| Activer les FPS… | Visible seulement si les FPS ne sont pas encore autorisés (voir plus bas) |
| Quitter | Ferme PerfOverlay |

### Lire le graphique

- Un point par seconde, la seconde la plus récente à droite.
- Le haut du graphique correspond au maximum des 30 dernières secondes, arrondi au multiple de 30 supérieur. L'échelle ne redescend que lorsque ce pic sort du graphique : une chute reste donc bien visible.
- **Rouge** : les FPS de la seconde sont tombés sous 80 % du niveau habituel, ou une image a mis au moins 3 fois plus de temps que d'habitude (saccade). Le chiffre FPS passe aussi en rouge.
- « – » : la fenêtre au premier plan n'affiche aucune image DirectX (bureau, application au repos…).

### Activer les FPS

Pour compter les images des jeux sans s'y injecter, PerfOverlay lit les événements DirectX de Windows. Windows réserve cette lecture aux administrateurs et aux membres du groupe **Utilisateurs du journal de performances**.

Si les FPS affichent toujours « – », faites un clic droit sur l'icône, puis **Activer les FPS…** : PerfOverlay vous ajoute à ce groupe après une autorisation administrateur. **Déconnectez-vous puis reconnectez-vous** (ou redémarrez) pour que le changement prenne effet. Autre solution : lancer PerfOverlay en administrateur.

### Températures

- **GPU AMD** : lue directement via le pilote AMD, sans rien installer.
- **CPU et autres cartes graphiques** : Windows ne les fournit pas. Elles s'affichent si [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) tourne en même temps (en administrateur).
- Une température passe en orange à 80 °C et en rouge à 90 °C.

## Limites connues

- **Plein écran exclusif** : aucune fenêtre ne peut s'afficher par-dessus un jeu dans ce mode. Choisissez **Plein écran fenêtré** (ou « sans bordure ») dans les options du jeu.
- Les FPS ont **1 à 2 secondes de retard** : c'est le délai avec lequel Windows transmet ces événements.
- Les jeux **Vulkan ou OpenGL** qui n'affichent pas leurs images via DirectX montrent « – ».
- Les FPS limités par la synchronisation verticale (V-Sync) plafonnent à la fréquence de l'écran : c'est normal.
- Interface en français uniquement.
- Seul l'écran principal est utilisé.

## Compiler soi-même

Aucun outil à installer : le compilateur C# est fourni avec Windows.

```bat
build.bat
```

Le script produit `PerfOverlay.exe` à partir de `PerfOverlay.cs`, `FpsSource.cs` et `AmdGpu.cs`.

| Fichier | Contenu |
|---|---|
| `PerfOverlay.cs` | Fenêtre, menu, rendu, CPU / GPU / RAM (compteurs de performance Windows) |
| `FpsSource.cs` | FPS à partir des événements DirectX de Windows (ETW) |
| `AmdGpu.cs` | Température des cartes AMD via la bibliothèque ADL du pilote |

Les réglages sont enregistrés dans `HKEY_CURRENT_USER\Software\PerfOverlay`.

## Licence

[MIT](LICENSE) : libre d'utilisation, de modification et de redistribution.

---

## English

**PerfOverlay** is a small, always-on-top, click-through performance overlay for Windows 10/11 (64-bit): FPS with a 30-second graph (green normally, red on drops and stutters), CPU usage and clock, GPU usage, temperature (AMD) and VRAM, and RAM.

- Download the zip from **Releases**, extract it, run `PerfOverlay.exe`. If SmartScreen warns, click *More info* → *Run anyway* (the exe is not code-signed; full source is here).
- Right-click the tray icon for position, size, graph style, autostart. **Ctrl+Shift+F12** shows/hides, **Ctrl+Shift+F11** lets you drag it.
- FPS is read from Windows DirectX events (no injection). It requires admin rights or membership in *Performance Log Users*. Use *Activer les FPS…* in the tray menu, then sign out and back in.
- CPU temperature needs [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) running.
- Exclusive fullscreen games hide all overlays: use borderless / windowed fullscreen.
- Build with `build.bat` (uses the C# compiler bundled with Windows). UI is French only. MIT licensed.
