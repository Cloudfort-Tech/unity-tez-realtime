# Multi-Platform Setup Guide

The Tez sample now supports **desktop (keyboard/gamepad)** and **mobile (touch joystick)** out of the box.

## What's Included

### Input Components

**TezMultiPlatformMove** (replaces TezKeyboardMove)
- Reads keyboard (WASD/arrows) + gamepad on desktop
- Reads virtual joystick on mobile
- Implements `ITezMoveInput` so `TezNetworkTransform` works with any input source

**TezMobileUI**
- Auto-detects touch devices at runtime
- Spawns a virtual joystick (bottom-left) only on mobile/tablet
- Self-disables on desktop (no overhead)

## Setup Steps

### 1. Update the TezPlayer Prefab

Open `Assets/TezSamples/Common/Prefabs/TezPlayer.prefab`:

1. **Remove** the old `TezKeyboardMove` component
2. **Add Component** → `TezMultiPlatformMove`
3. **Add Component** → `TezMobileUI`

That's it. The prefab now works on both desktop and mobile.

### 2. Test in Editor

- **Desktop**: Press Play, use WASD/arrows or gamepad to move
- **Mobile**: Connect a device or use Unity Remote — touch joystick appears automatically

### 3. Build for Mobile

#### Android
1. File → Build Profiles → Android
2. Switch Platform
3. Player Settings:
   - **Minimum API Level**: Android 7.0 (API 24) or higher
   - **Scripting Backend**: IL2CPP (recommended) or Mono
   - **Target Architectures**: ARM64 (modern devices)
4. Build and Run

#### iOS
1. File → Build Profiles → iOS
2. Switch Platform
3. Player Settings:
   - **Target minimum iOS Version**: 12.0 or higher
   - **Architecture**: ARM64
4. Build (generates Xcode project)
5. Open in Xcode, configure signing, build to device

## How It Works

### Input Flow

```
Desktop: Keyboard/Gamepad → TezMultiPlatformMove.GetMove() → TezNetworkTransform
Mobile:  Touch → OnScreenStick → TezMultiPlatformMove.GetMove() → TezNetworkTransform
```

Both paths feed the same `ITezMoveInput` interface, so the network sync code doesn't change.

### Mobile UI Spawning

`TezMobileUI.Awake()` checks:
```csharp
Application.isMobilePlatform || SystemInfo.deviceType == DeviceType.Handheld
```

If true, it creates a Canvas with an `OnScreenStick` (Unity's built-in virtual joystick) and wires it to `TezMultiPlatformMove.MobileStick`.

## Customization

### Joystick Position/Size

In `TezMobileUI`:
```csharp
public float JoystickSize = 120f;  // Pixels
public float Margin = 40f;         // From screen edges
```

### Add Fire Button

Create a similar `TezMobileFire` component:
```csharp
var fireButton = canvasGO.AddComponent<UnityEngine.UI.Button>();
fireButton.onClick.AddListener(() => {
    // Trigger fire action
});
```

Or use `OnScreenButton` from the Input System package.

### VR / Other Input

Implement `ITezMoveInput` with your input source:
```csharp
public class TezVRMove : MonoBehaviour, ITezMoveInput
{
    public Vector2 GetMove()
    {
        // Read from VR controllers, eye tracking, etc.
        return moveDirection;
    }
}
```

Then swap it on the prefab — no other code changes needed.

## Troubleshooting

**No joystick on mobile?**
- Ensure Input System package is installed (Window → Package Manager)
- Check that `ENABLE_INPUT_SYSTEM` is defined (it should be by default)
- Verify the device has touch support (`SystemInfo.deviceType`)

**Joystick appears on desktop?**
- `TezMobileUI` checks `Application.isMobilePlatform` — in the editor, it assumes touch for testing
- To test desktop-only, temporarily comment out the `#if UNITY_EDITOR` block in `IsTouchDevice()`

**Input not working after prefab swap?**
- Make sure you removed `TezKeyboardMove` completely
- Verify `TezMultiPlatformMove` is on the same GameObject as `TezNetworkTransform`
- Check the console for compile errors

## Platform-Specific Notes

### Performance
- Mobile UI canvas uses `ScreenSpaceOverlay` (cheapest render mode)
- Joystick only updates when touched (no per-frame overhead when idle)
- `TezMobileUI` disables itself on non-touch devices

### Screen Scaling
The Canvas uses `ScaleWithScreenSize` so the joystick scales appropriately on different resolutions. Adjust `JoystickSize` if needed for very small/large screens.

### Input System Package
Both scripts use `#if ENABLE_INPUT_SYSTEM` guards, so they compile even if the Input System package isn't installed (mobile features just won't work).
