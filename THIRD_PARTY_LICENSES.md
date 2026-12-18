# Third Party Licenses

GuardianLink uses the following open-source software libraries and frameworks:

## 1. Microsoft.Data.Sqlite / SQLite
- **License**: MIT / Public Domain
- **Usage**: Local encrypted data persistence on Windows.

## 2. BCrypt.Net-Next
- **License**: MIT
- **Usage**: Secure password hashing for parent authorization credentials.

## 3. Newtonsoft.Json
- **License**: MIT
- **Usage**: JSON serialization for local API protocol and communication payloads.

## 4. OkHttp
- **License**: Apache License 2.0
- **Usage**: Android HTTP client for local network communication.

## 5. AndroidX Libraries / Jetpack
- **License**: Apache License 2.0
- **Usage**: Modern Android UI components and preferences management.

## 6. Premium Brand Assets (Generated 2026-08-21)
- **License**: Original — generated for GuardianLink, no third-party license required
- **Usage**: `windows/GuardianLink.App/Resources/app_icon.*`, `hero_onboarding.png`, `illustration_*.png`, `bg_pattern.png`, `play_store_feature.png` and Android `drawable-xxxhdpi/*`, `drawable/ic_shield*`, `ic_lock`, `ic_clock`, `ic_gamepad`, `ic_play`, `ic_users`, `ic_moon`, `ic_bell`, `ic_chart`, `ic_globe`, `ic_warning`, `ic_check_circle`, `ic_qr_code`
- **Note**: File icon is embedded via `<ApplicationIcon>Resources\app_icon.ico</ApplicationIcon>`. All illustrations are original programmatic renders for a paid-app premium theme (dark, trusted, non-alarming). No stock photos of children are used.

## 7. Inter / Sora Typography (if added)
- **License**: SIL Open Font License 1.1
- **Usage**: Optional heading font for premium screens (currently system sans-serif-medium is used; OFL fonts can be dropped into `android/res/font/` and `windows/Resources/` without code changes).
