# Runbook: try Release 1.0 on a Windows 11 PC (WSL2, one-person local install)

For the product owner. This installs the release package on your own PC so you can run `docs/release/acceptance-script-1.0.md`. It is a trial install:
no HTTPS, no real mail server, test vendor keys. Never use it for real employee data.

**What was tested.** On Ubuntu 24.04 (the same system WSL2 gives you) the release package was built and `build/release/test/install-test.sh` passed
(install, first platform admin, a provisioned customer, smoke suite, worker jobs). A browser-style `Host: name:5080` header was accepted for both console and customer.
**Then run on a Windows 11 PC (11 December 2026):** WSL2 with systemd, the ClamAV signature download and Google Chrome installed; the install, a provisioned customer and `smoke.sh` (`0 check(s) failed`) worked.
That run found the corrections below (marked "Windows run"). Not yet checked there: PDF output and the acceptance script itself.
If a step fails, send the message you see.

**Names.** Windows run: the console keeps you signed in with a Secure cookie, which browsers do not store on plain `http://` for ordinary names such as `console.erp.local`
(the console then signs you out after 5 minutes and a form submit ends on "Your session has ended"). Names ending in `.localhost` are accepted by the browser on plain HTTP
and resolve to this PC without a hosts file, so this runbook uses `console.erp.localhost` and `demo.erp.localhost`.

## 1. WSL2 with Ubuntu (10 minutes)
PowerShell: `wsl --install -d Ubuntu-24.04` (Windows run: no administrator rights or restart were needed on a PC that already had WSL2; if Windows asks, use PowerShell as Administrator and restart), create your Linux user. In Ubuntu:
```bash
printf "[boot]\nsystemd=true\n" | sudo tee /etc/wsl.conf
```
PowerShell: `wsl --shutdown`. Open Ubuntu again.

## 2. Software (inside Ubuntu)
```bash
sudo apt update
sudo apt install -y git curl openssl python3 qpdf clamav-daemon clamav-freshclam postgresql-16 postgresql-client-16 dotnet-sdk-10.0 ca-certificates
curl -fsSL https://deb.nodesource.com/setup_22.x | sudo -E bash - && sudo apt install -y nodejs && sudo corepack enable
curl -fsSLo /tmp/chrome.deb https://dl.google.com/linux/direct/google-chrome-stable_current_amd64.deb && sudo apt install -y /tmp/chrome.deb
```
Ubuntu's own `chromium` is a snap and does not run well in WSL, so Google Chrome is used for PDFs. `node -v` must say 22.

ClamAV (virus scan of uploads) must listen on port 3310:
```bash
printf "TCPSocket 3310\nTCPAddr 127.0.0.1\n" | sudo tee -a /etc/clamav/clamd.conf
sudo systemctl stop clamav-freshclam && sudo freshclam && sudo systemctl start clamav-freshclam
sudo systemctl daemon-reload && sudo systemctl restart clamav-daemon.socket clamav-daemon
printf 'PING\n' | timeout 60 bash -c 'exec 3<>/dev/tcp/127.0.0.1/3310; echo PING >&3; head -1 <&3'
```
The last line must print `PONG`. Windows run: on Ubuntu 24.04 systemd opens ClamAV's sockets from `clamd.conf` only at `daemon-reload`; without it nothing listens on 3310.
PostgreSQL:
```bash
sudo service postgresql start
sudo -u postgres psql -c "alter user postgres password 'postgres'"
```

## 3. Build the release (about 3 minutes)
Keep the code in your Linux home, not under `/mnt/c`.
```bash
cd ~ && git clone https://github.com/isamad123/erp.git && cd erp
build/release/package.sh --version 1.0.0 --out ~/release
```
It ends with a warning that the build is unsigned: that is correct for a trial.

## 4. Unpack under /opt (not your home)
The install runs the programs as a separate service user `erp`. Your home folder is private, so that user could not read a release unpacked there
(the API then stops with "Permission denied"). Use `/opt`:
```bash
sudo mkdir -p /opt/erp && sudo tar -xzf ~/release/erp-1.0.0-onprem.tar.gz -C /opt/erp
sudo chmod 755 /opt/erp
```

## 5. Vendor key, mail catcher, settings
You play the vendor: make a test licence key, and start a small mail catcher so the console's e-mailed links land in a folder.
```bash
sudo mkdir -p /etc/erp/keys && cd /etc/erp/keys
sudo openssl ecparam -name prime256v1 -genkey -noout | sudo openssl pkcs8 -topk8 -nocrypt -out ent-private.pem
sudo openssl ec -in ent-private.pem -pubout -out ent-public.pem
sudo chmod 755 /etc/erp /etc/erp/keys

mkdir -p ~/mails
nohup python3 ~/erp/build/release/test/smtp_sink.py --port 2525 --out ~/mails > ~/smtp-sink.log 2>&1 &

sudo cp /opt/erp/erp-1.0.0/deploy/profiles/onprem.env.example /etc/erp/erp.env && sudo chmod 600 /etc/erp/erp.env
sudo sed -i \
 -e 's|^ERP_PG_HOST=.*|ERP_PG_HOST=127.0.0.1|' \
 -e 's|^ERP_PG_ADMIN_PASSWORD=.*|ERP_PG_ADMIN_PASSWORD=postgres|' \
 -e 's|^ERP_CONSOLE_HOST=.*|ERP_CONSOLE_HOST=console.erp.localhost|' \
 -e 's|^ERP_PLATFORM_ADMIN_EMAIL=.*|ERP_PLATFORM_ADMIN_EMAIL=admin@erp.local|' \
 -e 's|^ERP_ENTITLEMENT_KEY_ID=.*|ERP_ENTITLEMENT_KEY_ID=ent-local-1|' \
 -e 's|^ERP_SMTP_HOST=.*|ERP_SMTP_HOST=127.0.0.1|' -e 's|^ERP_SMTP_PORT=.*|ERP_SMTP_PORT=2525|' -e 's|^ERP_SMTP_SECURITY=.*|ERP_SMTP_SECURITY=none|' \
 -e 's|^ERP_MAIL_FROM=.*|ERP_MAIL_FROM=no-reply@erp.local|' -e 's|^ERP_OPERATOR_EMAIL=.*|ERP_OPERATOR_EMAIL=admin@erp.local|' \
 /etc/erp/erp.env
```
The mail catcher stops when WSL stops: start it again (the `nohup` line) before using the console after a restart.

## 6. Install and start
```bash
sudo /opt/erp/erp-1.0.0/deploy/install.sh --profile onprem --env /etc/erp/erp.env --generate-keys yes --start yes
```
It must end with `install of 1.0.0 (onprem) done`. It put generated keys into `/etc/erp/erp.env`: copy that file somewhere safe (a trial can lose it; a real
customer cannot). Without systemd units the hosts stop when WSL stops; start them again with the same command (it is safe to repeat).
Windows run: the installer does not restart an API that is already running and leaves older workers running. After changing a setting, stop the old ones first
(`ps -eo pid,cmd | grep Erp.Host`, then `sudo kill <pid>`), then run the install command again.

## 7. Windows hosts file: not needed
Windows run: `*.localhost` names resolve to this PC by themselves in Chrome and Edge (and `curl`), so no hosts file edit is needed. Test in Windows:
`http://console.erp.localhost:5080/health` shows `Healthy`. (Only if you chose names that do not end in `.localhost`: add them to `C:\Windows\System32\drivers\etc\hosts`
from an **administrator PowerShell**, `Add-Content -Path C:\Windows\System32\drivers\etc\hosts -Value "127.0.0.1  name"`; elevated Notepad saves failed silently in the Windows run. Such names also lose the console login after 5 minutes, see "Names".)

## 8. First platform admin
```bash
cat > ~/m.sh <<'EOF'
#!/bin/bash
# run the migrator as the service user: migrator.env is readable by "erp" only
sudo -u erp bash -c 'set -a; . /var/lib/erp/migrator.env; set +a; cd /var/lib/erp/trial; exec dotnet /opt/erp/erp-1.0.0/migrator/Erp.Host.Migrator.dll "$@"' _ "$@"
EOF
chmod +x ~/m.sh; sudo mkdir -p /var/lib/erp/trial && sudo chown erp /var/lib/erp/trial
~/m.sh platform admin-link --email admin@erp.local --host console.erp.localhost
```
(Windows run: sourcing `migrator.env` as yourself fails with "Permission denied".)
The link starts with `https://console.erp.localhost/activate?...`. In the browser **change the start to `http://console.erp.localhost:5080/activate?...`** (no HTTPS here).
Choose a password, scan the authenticator code with a phone app. Then in the console (Platform users) invite **a second person with the role `provisioning`**,
for example `prov@erp.local`. The admin role may not create customers. The invitation arrives as a file in `~/mails`: `grep -o 'https://[^ ]*activate[^ ]*' ~/mails/*.eml`,
open it with the same `http://...:5080` change, choose a password, and scan that person's authenticator code too (a second entry in the same phone app).

## 9. The demo customer
```bash
~/m.sh entitlement draft --edition business --tenant demo --out demo-payload.json
# signing is the vendor's act: the test private key is readable by root only (Windows run), so sign as root
sudo bash -c 'cd /var/lib/erp/trial && set -a && . /var/lib/erp/migrator.env && set +a && dotnet /opt/erp/erp-1.0.0/migrator/Erp.Host.Migrator.dll entitlement sign --payload demo-payload.json --key-id ent-local-1 --private-key /etc/erp/keys/ent-private.pem --out demo-entitlement.json && chown erp demo-entitlement.json && chmod 644 demo-entitlement.json'
~/m.sh tenant provision --code demo --name "Demo Company" --host demo.erp.localhost --region pk-1 --country PK --currency PKR --size-profile sme \
  --cluster main --legal-name "Demo Company (Private) Limited" --admin-email hr.admin@erp.local --admin-name "Demo HR Admin" \
  --entitlement demo-entitlement.json --as prov@erp.local --otp <6-digit code of prov@erp.local from the phone app>
```
(`m.sh` runs in `/var/lib/erp/trial`, so the draft and signed files are there.) The code lasts about 30 seconds: have the phone app open before you run the last command.
The customer's first administrator's activation link is printed at the end, and also e-mailed: `grep -o 'https://[^ ]*activate[^ ]*' ~/mails/*.eml | tail -1`, again changed to
`http://demo.erp.localhost:5080/activate?...`. Wait 30 seconds after provisioning: the API learns new host names within its host cache time.

## 9b. Publish the Pakistan pack (needed for acceptance step 1.3)
Windows run: the customer's Settings > Packs list stays empty until the vendor publishes a pack; the release does not do it. You play the vendor again: a test pack key, then build, sign, publish (the publish needs the provisioning person's code, so have the phone app open):
```bash
sudo sh -c 'cd /etc/erp/keys && openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt -out pack-private.pem && openssl ec -in pack-private.pem -pubout -out pack-public.pem && chmod 644 pack-public.pem'
sudo cp -r ~/erp/packs/country-pk /var/lib/erp/trial/ && sudo chown -R erp /var/lib/erp/trial/country-pk
~/m.sh signing-key add --key-id pack-local-1 --public-key /etc/erp/keys/pack-public.pem --purpose pack
~/m.sh pack build --folder country-pk --out country-pk.zip
sudo bash -c 'cd /var/lib/erp/trial && set -a && . /var/lib/erp/migrator.env && set +a && dotnet /opt/erp/erp-1.0.0/migrator/Erp.Host.Migrator.dll pack sign --pack country-pk.zip --key-id pack-local-1 --private-key /etc/erp/keys/pack-private.pem --out country-pk-signed.zip && chown erp country-pk-signed.zip && chmod 644 country-pk-signed.zip'
~/m.sh pack publish --file country-pk-signed.zip --as prov@erp.local --otp <6-digit code of prov@erp.local>
```
`~/m.sh pack list` must show `country-pk 1.1.0`. Reload Settings > Packs as the customer's administrator and install it (an impact preview comes first).

## Known blocker: the first administrator cannot give module roles
Windows run (R-622, CR-132): the first administrator holds Tenant Admin, which has no `hrm.*` permissions, so "nobody grants what they do not hold" refuses every HR and payroll role
("You cannot give access that you do not have yourself."). Acceptance step 1.2 cannot be done through the screens until CR-132 is ruled and built. For a trial only, the roles of the test people can be written directly into
`iam.user_roles` of the customer database (`erp_t_<code>`) with a reason that says so; this bypasses the access rule and its audit and must be noted as a workaround on the acceptance sheet.

## 10. Check, then accept
```bash
/opt/erp/erp-1.0.0/deploy/smoke.sh --url http://127.0.0.1:5080 --console console.erp.localhost --customer demo.erp.localhost
```
It must report `0 check(s) failed`. Then follow `docs/release/acceptance-script-1.0.md` at `http://demo.erp.localhost:5080`, and for the cross-customer check (step 20)
make a second customer (repeat step 9 with another code and a host name such as `other.erp.localhost`; no hosts file entry is needed).

## Problems seen
- Console says "Your session has ended" soon after signing in, or on saving a form: the address is not a `.localhost` name (see "Names").
- A name ending in `.localhost` answers 404 `errors.tenant.not_found` on the console: the API was started before `ERP_CONSOLE_HOST` changed. Stop the old API and run the install command again (step 6).
- Nothing listens on port 3310: run `sudo systemctl daemon-reload` and restart `clamav-daemon.socket` and `clamav-daemon` (step 2).
- API log says `Permission denied`: the release is under a private folder (your home). Use `/opt` (step 4).
- Uploads fail with a scan error: ClamAV is not running on port 3310 (`sudo systemctl status clamav-daemon`; the signature download in step 2 must have worked).
- PDFs (letters, payslips) fail: Chrome is missing; check `/usr/bin/google-chrome` exists.
- Logs: `/var/lib/erp/logs/api.log` and `worker.log`.
