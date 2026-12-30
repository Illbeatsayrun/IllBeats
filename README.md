# IllBeats

![Logo IllBeats](Assets/logo.png)

**Des raccourcis globaux pour piloter Spotify sous Windows.**

IllBeats permet de régler le volume interne de Spotify, de changer de piste et de gérer la lecture sans avoir à ramener l’application au premier plan.

## Fonctionnalités

- Raccourcis globaux personnalisables pour régler le volume Spotify, changer de piste et mettre la lecture en pause ou la reprendre.
- Réglage du volume de l’appareil Spotify actif via l’API officielle (Spotify Premium requis), sans modifier le volume général de Windows.
- Commandes de piste et lecture/pause envoyées directement à l’API Spotify.
- Pas de volume ajustable : 2, 5, 10 ou 15 %.
- Préférences conservées entre les lancements.
- Connexion Spotify sécurisée par OAuth PKCE, sans secret client embarqué.

## Raccourcis par défaut

| Action | Raccourci |
| --- | --- |
| Augmenter le volume | Ctrl + Alt + flèche haut |
| Diminuer le volume | Ctrl + Alt + flèche bas |
| Piste suivante | Ctrl + Alt + Page bas |
| Piste précédente | Ctrl + Alt + Page haut |
| Lecture / pause | Ctrl + Alt + Espace |

Les raccourcis sont personnalisables depuis l’application. Clique sur un raccourci puis appuie sur **Suppr** ou **Retour arrière** pour ne lui en attribuer aucun. Les commandes de lecture nécessitent une connexion Spotify et un appareil actif.

## Première connexion

1. Crée une application dans le [tableau de bord Spotify Developer](https://developer.spotify.com/dashboard).
2. Dans ses paramètres, ajoute exactement cette Redirect URI : `http://127.0.0.1:43821/callback`.
3. Copie son **Client ID** dans IllBeats puis clique sur **Connecter Spotify** et accepte les autorisations dans le navigateur.
4. Lance la lecture Spotify sur l’appareil dont tu veux régler le volume.

Le compte doit avoir Spotify Premium et un appareil de lecture actif. Spotify peut refuser la modification si aucun appareil n’est actif.

La publication du code ne donne pas automatiquement accès à l’API Spotify : chaque utilisateur doit configurer son propre Client ID. Les règles de quotas Spotify restent applicables ([documentation officielle](https://developer.spotify.com/documentation/web-api/concepts/quota-modes)).

## Prérequis

- Windows 10 ou 11
- Un compte Spotify Premium
- .NET 8 SDK pour compiler depuis les sources

## Compiler

Depuis le dossier du projet :

```powershell
dotnet restore
dotnet publish .\IllBeats.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o .\publish
```

Le résultat est `publish\IllBeats.exe`. Conserve aussi le dossier `publish\Assets` à côté de l’exécutable : il contient les images utilisées par l’interface et la fenêtre.

## Confidentialité

IllBeats n’a pas de télémétrie. Pour l’autorisation, le contrôle du volume, le changement de piste et la lecture/pause, elle communique directement avec les API officielles de Spotify, sans secret client embarqué. Le Client ID et les préférences (dont les raccourcis) sont conservés dans `%APPDATA%\IllBeats\settings.json`; les jetons OAuth sont chiffrés avec DPAPI pour le compte Windows courant dans `%APPDATA%\IllBeats\spotify-tokens.bin`. Au premier lancement de cette version, les paramètres et jetons existants sont copiés vers ce nouveau dossier; les fichiers d’origine ne sont pas supprimés. Les raccourcis globaux sont actifs pendant l’exécution.

## Licence

Aucune licence n’est accordée pour l’instant. Le dépôt est public pour consultation, mais la réutilisation, la modification et la redistribution du code ou des visuels nécessitent l’autorisation de leur auteur.
