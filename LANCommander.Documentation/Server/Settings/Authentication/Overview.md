---
title: Authentication
sidebar_label: Overview
sidebar_position: 1
---

# Authentication

LANCommander can delegate sign-in to external identity providers in addition to its
built-in local accounts. Two provider protocols are supported:

- **OpenID Connect (OIDC)** — recommended. The provider exposes a discovery document
  (the *well-known configuration URL*) that LANCommander uses to resolve all of its
  endpoints automatically.
- **OAuth2** — for providers that do not offer OIDC discovery. You supply each endpoint
  (authorization, token, user info) by hand.

:::info
SAML is listed in the provider type list but is **not implemented**. Selecting it will
prevent the provider from being registered.
:::

Providers are configured under **Settings → Authentication → External Providers**. A
**server restart is required** for changes to authentication providers to take effect.

## Configuring a provider

Each provider shares a common set of fields, plus a few that depend on the type.

| Field | Applies to | Description |
| --- | --- | --- |
| Name | All | Display name shown on the login button. |
| Color / Icon | All | Styling for the login button. |
| Type | All | `OAuth2` or `OpenIdConnect`. |
| Client ID / Client Secret | All | Credentials issued by the provider. |
| Configuration Endpoint | OIDC | The provider's `.well-known/openid-configuration` URL. |
| Authorization / Token / User Info Endpoint | OAuth2 | The provider's individual endpoints. |
| Scopes | All | Scopes requested during sign-in (see below). |
| Claim Mappings | All | How provider claims map onto LANCommander users (see below). |
| Role Mappings | All | Translates provider role/group values into LANCommander roles (see [Role synchronization](#role-synchronization)). |

### Redirect URLs

When registering LANCommander with your provider, configure the redirect (callback) URL
to match the protocol:

| Type | Redirect URL |
| --- | --- |
| OpenID Connect | `http(s)://<ServerAddress>/SignInOIDC` |
| OAuth2 | `http(s)://<ServerAddress>/SignInOAuth` |

:::info
If you see `Correlation failed.` errors in the logs, review your
[cookie policy settings](/Server/Settings/Authentication/Security).
:::

## Scopes

Scopes determine which information the provider releases during sign-in. At minimum an
OIDC provider needs `openid`; `profile` and `email` are commonly added so the user's
name and email claims are returned. Some providers expose a `roles` or `groups` scope
for [role synchronization](#role-synchronization).

## Claim mappings

A **claim mapping** projects a claim returned by the provider onto a destination claim
that LANCommander understands and applies to the user on login.

- **Claim** (the source) is a key in the provider's user-info response, e.g.
  `preferred_username`.
- **Destination** (the target) is one of the well-known names below.

For OIDC providers the configured claim mappings run over the user-info endpoint
response, so make sure the scopes you request actually cause those claims to be returned.

### Recognized destinations

| Destination | Maps to | Notes |
| --- | --- | --- |
| `nameidentifier` | External unique ID | **Required** — links the provider login to a LANCommander account. |
| `name` | Username | |
| `email` | Email address | |
| `alias` | Display alias | |
| `role` (or `roles`) | Role(s) | Array values are expanded into multiple roles; nested keys are supported with dotted paths (e.g. `realm_access.roles`). Values are translated through the provider's [role mappings](#role-mappings), or used directly as role names when none are configured. |

The full `http://schemas.xmlsoap.org/...` claim URIs are also accepted for `name`,
`email`, and `nameidentifier`.

## First sign-in and auto-provisioning

When someone signs in through a provider whose external ID isn't linked to a
LANCommander account yet, what happens depends on two settings under
**Settings → Authentication**:

| Allow Registration | Auto-provision external users | Result |
| --- | --- | --- |
| Off | — | Sign-in is refused. Existing users can still link the provider from their profile. |
| On | On (default) | The account is created immediately from the `name`, `email`, and `alias` claims, and the external ID is linked. |
| On | Off | The user is sent to the registration page to choose their username and confirm their details. |

An auto-provisioned account:

- is approved immediately unless **Require Account Approval** is enabled;
- is given the configured default role, then any roles from
  [role synchronization](#role-synchronization).

If the login has no usable username claim, or the username already belongs to an existing
LANCommander account, auto-provisioning is skipped and the user is sent to the
registration page instead. An existing account is never taken over by matching username.

## Discovery (OIDC)

For OpenID Connect providers, the **Discover** button next to the claim mappings reads
the provider's discovery document and configures the provider for you:

- **Standard claims are mapped automatically.** When the provider advertises them, the
  following are mapped:

  | Destination | Source claim (first advertised wins) |
  | --- | --- |
  | `nameidentifier` | `sub` |
  | `email` | `email` |
  | `name` | `preferred_username` → `name` → `username` |
  | `alias` | `nickname` → `name` |
  | `role` | `roles` → `groups` |

- **Base scopes are added automatically.** `openid` is always added (it is required for
  the OIDC flow); `profile`, `email`, `roles`, and `groups` are added when the provider
  advertises them.
- Any other advertised claims appear as clickable suggestions you can add as mappings,
  and as autocomplete options while editing a mapping.

Discovery never overwrites mappings or scopes you have already configured, and re-running
it adds nothing new.

:::info
The discovery document's `claims_supported` and `scopes_supported` lists are **advisory**.
They are optional in the OIDC spec and many providers under-report them, so treat the
results as suggestions — you can always add claims and scopes manually.
:::

## Role synchronization

If a provider has a claim mapped to `role`, LANCommander syncs the user's roles on every
login through that provider. Providers without a `role` mapping never change a user's
roles.

The Administrator role and the configured default role are **never removed**
automatically, under either mode below.

### Role mappings

Role mappings translate the values your provider sends into LANCommander roles. For
example, map the group `lan-admins` to **Administrator** and `lan-players` to **Players**.

When a provider has at least one role mapping:

- Only mapped values grant roles. Any other values are ignored.
- Only the mapped roles are managed. A mapped role is added when its value is present and
  removed when it isn't. Roles assigned by hand in LANCommander are left alone.
- Values are matched case-insensitively. Several values can map to the same role.

### Without role mappings

When a provider has no role mappings, each value is used directly as a role name:

- Roles named in the claims that don't yet exist are created automatically.
- Any role the user holds that isn't in the claims is removed, including roles assigned by
  hand.

:::warning
Without role mappings, any value your provider sends becomes a role, so a group
literally named `Administrator` grants full admin access. If your users or anyone
outside your organization can create or name groups at the provider, configure role
mappings instead.
:::

## Provider examples

See the [External Providers](/Server/Settings/Authentication/External%20Providers/Authentik)
section for ready-to-use configuration examples.
