# GDEditorBridge (addon)

A Godot 4 editor addon that binds a stateless `127.0.0.1` HTTP + JSON API into the live editor, so
any agent, script or CI job can inspect and drive the editor that currently has this project open:
scene tree queries, screenshots, play/stop, C# build status, plugin reload, resource dependency
graph and `execute-script` as the escape hatch.

This folder is the addon on its own. **The full documentation is the repository root `README.md`**,
which is not part of the folder you copied. Read it there for the endpoint list, all configuration
keys and the development notes.

## Install

1. Copy the whole `GDEditorBridge/` folder into your project, so that it sits at
   `res://addons/GDEditorBridge/`. The plugin entry point is `plugin.cfg` -> `plugin.gd`. Leave
   the files and subfolders as they are.

2. Enable it (one line): **Project Settings > Plugins > GDEditorBridge > Enable.**
3. On editor startup the plugin binds the first free port in `17871`-`17880` on `127.0.0.1` and
   publishes a discovery file. Read it to find the bridge:

   | Where | Path |
   | --- | --- |
   | Project-local mirror (normally git-ignored) | `res://.godot/gd-editor-bridge.json` |
   | `user://` (survives moving the project) | `user://gd-editor-bridge.json` |

   Both hold the same JSON: `url`, `host`, `port`, `pid`, `started`, `auth`, `capabilities`,
   `endpoints` and the full `config` surface. Poll the file for `url`, then `GET /health` on it to
   confirm liveness.

The addon is editor-only and self-contained: a running game needs nothing here, and a project
without C# simply never loads `probe/GdEditorBridgeAlcProbe.cs`. Every setting is an optional
`gd_editor_bridge/*` key in `project.godot`.
With no setting set, the addon binds loopback with authentication off.
