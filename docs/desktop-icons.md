# Desktop icons

Windows often scrambles the desktop icons when the primary display changes. QuickSwitch can put them back.
Everything here is off until you turn it on under **Desktop icons** in the menu.

| Setting | What it does |
|---|---|
| **Restore icons after switching** | Puts the icons back after you switch displays. |
| **Restore icons when Windows starts** | Puts the icons back if a restart has mixed them up. Needs the setting above. |
| **Tighter icon grid** | Replaces Windows' "Align icons to grid" with a grid that has less empty space, so more icons fit in each column. |
| **Use one layout for all screens** | Uses the same icon layout whichever display is primary. Needs the other two settings. |

## How the restore and layout settings work together

*Restore icons after switching* decides **whether** QuickSwitch puts your icons back.
*Use one layout for all screens* decides **which layout** it uses when it does.

| Restore | One layout | What happens after a switch |
|---|---|---|
| Off | Greyed out | Windows decides where the icons go. |
| On | Off | Each primary display gets its own layout back. |
| On | On | All primary displays use one layout: move an icon on one, and it moves on the others too. |

The icons are not locked. Move them whenever you like, and QuickSwitch remembers the new spots.

## Good to know

- *Restore icons when Windows starts* only acts within three minutes of signing in. If you start QuickSwitch yourself
  later, it leaves the icons alone, because you may have moved them while it was closed.
- One layout only works between displays that fit the same number of icons. See below.
- While the tighter grid is on, QuickSwitch keeps Windows' "Align icons to grid" off. Turning the tighter grid off
  restores it.
- The tighter grid does nothing while Windows' "Auto arrange icons" is on, so turn that off first.

## Which displays can use one layout

What counts is the resolution divided by the scaling. A 4K display at 200% has as much room as a 1080p display at 100%.
These are the columns and rows with normal icons and the taskbar at the bottom:

| Columns × rows | 1080p | 1440p | 4K |
|---|---|---|---|
| 25 × 10 | 100% | – | 200% |
| 20 × 8 | 125% | – | 250% |
| 16 × 6 | 150% | 200% | 300% |
| 33 × 13 | – | 100% | 150% |

The **Desktop icons** menu shows whether your displays match. If another scaling would make them match, it says which
one, for example "Set TV to 200% to match Monitor". Click that line to open the display settings in Windows; QuickSwitch
never changes the scaling itself. Displays that don't match each keep their own layout.

A display is compared once it has been the primary display. Displays with different shapes, such as an ultrawide and
a normal widescreen, usually don't match.
