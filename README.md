# IllBeats

![Logo IllBeats](Assets/logo.png)

**Des raccourcis globaux pour piloter Spotify sous Windows.**

IllBeats permet de régler le volume de Spotify et de changer de piste sans avoir à ramener l’application au premier plan.

## Fonctionnalités

- Raccourcis globaux personnalisables pour augmenter ou diminuer le volume, passer au morceau suivant ou revenir au précédent.
- Réglage du volume de la session audio Spotify, sans modifier le volume général de Windows.
- Pas de volume ajustable : 2, 5, 10 ou 15 %.
- Préférences conservées entre les lancements.

## Raccourcis par défaut

| Action | Raccourci |
| --- | --- |
| Augmenter le volume | Ctrl + Alt + flèche haut |
| Diminuer le volume | Ctrl + Alt + flèche bas |
| Piste suivante | Ctrl + Alt + Page bas |
| Piste précédente | Ctrl + Alt + Page haut |

Les commandes de piste envoient les touches multimédias Windows. Si plusieurs lecteurs sont ouverts, Windows peut les transmettre à un autre lecteur actif.

## Prérequis

- Windows 10 ou 11
- Spotify Desktop
- .NET 8 SDK pour compiler depuis les sources

## Compiler

Depuis le dossier du projet :

```powershell
dotnet restore
dotnet publish .\IllBeats.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o .\publish
```

Le résultat est `publish\IllBeats.exe`. Conserve aussi le dossier `publish\Assets` à côté de l’exécutable : il contient les images utilisées par l’interface et la fenêtre.

## Confidentialité

L’application ne contient pas de télémétrie ni de code de connexion réseau. Elle utilise les API audio Windows, enregistre les raccourcis globaux pendant son exécution et conserve uniquement les préférences dans `%APPDATA%\SpotifyHotkeys\settings.json`.

## Licence

Aucune licence n’est accordée pour l’instant. Le dépôt est public pour consultation, mais la réutilisation, la modification et la redistribution du code ou des visuels nécessitent l’autorisation de leur auteur.
