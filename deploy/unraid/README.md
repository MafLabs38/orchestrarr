# Orchestrarr on Unraid

`orchestrarr.xml` is the template of the container for Unraid's Docker manager, and the base of a future Community Applications listing. It holds the standard install of the main README (*Install*): one container, the appdata folder, Portarr, one read-only GitHub token, the description file and the first administrator. Everything else is under *Show more settings*, empty by default.

## Install it by hand (before a listing exists)

1. Copy `orchestrarr.xml` to `/boot/config/plugins/dockerMan/templates-user/my-orchestrarr.xml` on the Unraid server.
2. In the appdata folder (`/mnt/user/appdata/orchestrarr` by default), create:
   - `description.yaml`: what Orchestrarr maintains (README, *Install*, step 2);
   - `admin-password`: the password of the first administrator, on one line; **delete it once you signed in** (it is read at the first start only, and appdata goes into every backup).
3. **Docker** → **Add Container** → choose *orchestrarr* in the templates, fill the Portarr address, its API key and the GitHub token, and apply.
4. Open the web interface and sign in (README, *Install*, step 4), then delete `admin-password`.

A second container on the same appdata refuses to start (the host holds a writer lock on `orchestrarr.db.lock`).

The container runs as `99:100` (`--user`, the owner of Unraid's appdata), never as root.

## Notes on the template

- It pulls `latest`, as Unraid's templates do, so that an update is one click; below 1.0 a release may change things (ADR 0009): pin a version (`ghcr.io/maflabs38/orchestrarr:<version>`) to choose when.
- Its `TemplateURL` and `Icon` point at the `main` branch: they answer once a release carries this folder.

## What a Community Applications listing will need

- A stable release, so that the `latest` tag of `ghcr.io/maflabs38/orchestrarr` is one, and the package public on GHCR.
- The template in a repository that Community Applications reads (a repository of templates, or this one), and its `TemplateURL` pointing at it.
- A support thread on the Unraid forum (the `Support` field), and the icon (`Icon`, a PNG).
- The overview in plain words, and every required field explained in the template itself: a person installs from it without reading the project.

## Open points, to check on a test install

These come from writing the template. Each one is a step where a person can fail; none is decided.

| Point | Today | What could make it lighter (a proposal) |
|---|---|---|
| Who owns the appdata | The image runs as its own non-root user; the template runs it as `99:100` | Checked on 2026-11-29 with another imposed user on a bind-mounted folder: the database, the cookie's keys and the lock are written, the health answers, the sign-in holds. To check once on Unraid itself, as `99:100` |
| Https | The session cookie is `Secure` by default: over plain `http://IP:port` the sign-in does not hold | A person on their own network sets *Cookie security* to `SameAsRequest`, which the host accepts and warns about in its log; or a reverse proxy in front |
| The first administrator | A password file to create in appdata before the first start | A first-start page that asks for the administrator, as the *arr applications do |
| The description file | Written by hand in YAML; the smallest one of the README is read with no problem (checked on 2026-11-29) | A starter file written at the first start, or the description edited from the interface |
| Portarr | Required: without it Orchestrarr has nothing to read | Said in the overview and in *Requires*; Portarr listed beside it |
