# GridShift

Torpedia code mod that moves a vessel inside its build grid, needs [TorpediaML](https://github.com/TorpediaML/TorpediaML).
A vessel built close to an edge of its grid can grow in that direction again after it is recentred.

- In port, with no water aboard, raise the vessel out of the water with the dock clamps, then right click the Build
  Grid Overlay key in the bottom bar and choose "Recentre vessel in grid...".
- The overlay shows the current grid (white), the grid after the shift and the cells the vessel takes (green, red when
  the vessel would not fit).
- Left click a cell: it becomes the centre of the grid. Right click cancels.

## Install

Extract `grid-shift-<version>.zip` into the game's mods folder, `Documents\My Games\Torpedia\Mods`
(`~/Documents/My Games/Torpedia/Mods` on Linux), so that it holds `GridShift\mod.toml`. Then enable it in the game's
mod list and start the game through TorpediaML.

## Licence

MIT, see [LICENSE](LICENSE).
