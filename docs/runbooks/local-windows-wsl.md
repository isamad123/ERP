# Runbook: try Release 1.0 on a Windows 11 PC (WSL2, one-person local install)

For the product owner. This installs the release package on your own PC so you can run `docs/release/acceptance-script-1.0.md`. It is a trial install:
no HTTPS, no real mail server, test vendor keys. Never use it for real employee data.

**What was tested.** On Ubuntu 24.04 (the same system WSL2 gives you) the release package was built and `build/release/test/install-test.sh` passed
(install, first platform admin, a provisioned customer, smoke suite, worker jobs). A browser-style `Host: name:5080` header was accepted for both console and customer.
**Not tested on Windows itself:** WSL2 and systemd set-up, Google Chrome for PDFs, the ClamAV signature download (blocked in the test container), the Windows hosts file.
If a step fails, send the message you see.

## 1. WSL2 with Ubuntu (10 minutes)
PowerShell as Administrator: `wsl --install -d Ubuntu-24.04`, restart if asked, create your Linux user. In Ubuntu:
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
sudo systemctl stop clamav-freshclam && sudo freshclam && sudo systemctl start clamav-freshclam clamav-daemon
```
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
 -e 's|^ERP_CONSOLE_HOST=.*|ERP_CONSOLE_HOST=console.erp.local|' \
 -e 's|^ERP_PLATFORM_ADMIN_EMAIL=.*|ERP_PLATFORM_ADMIN_EMAIL=admin@erp.local|' \
 -e 's|^ERP_PLATFORM_ADMIN2_EMAIL=.*|ERP_PLATFORM_ADMIN2_EMAIL=admin2@erp.local|' -e 's|^ERP_PLATFORM_ADMIN2_NAME=.*|ERP_PLATFORM_ADMIN2_NAME="Second Admin"|' \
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

## 7. Windows hosts file
Notepad as Administrator, open `C:\Windows\System32\drivers\etc\hosts`, add at the end:
```
127.0.0.1  console.erp.local
127.0.0.1  demo.erp.local
```
Test in Windows: `http://console.erp.local:5080/health` shows OK.

## 8. The two platform admins
```bash
sudo -s   # the settings files are root's
M="dotnet /opt/erp/erp-1.0.0/migrator/Erp.Host.Migrator.dll"
set -a; . /var/lib/erp/migrator.env; set +a
$M platform admin-link --email admin@erp.local --host console.erp.local
$M platform admin-link --email admin2@erp.local --host console.erp.local   # what one asks for, the other approves
```
Each link starts with `https://console.erp.local/activate?...`. In the browser **change the start to `http://console.erp.local:5080/activate?...`** (no HTTPS here).
Choose a password, scan the authenticator code with a phone app. Then in the console (Platform users) invite **a second person with the role `provisioning`**,
for example `prov@erp.local`. The admin role may not create customers. The invitation arrives as a file in `~/mails`: `grep -o 'https://[^ ]*activate[^ ]*' ~/mails/*.eml`,
open it with the same `http://...:5080` change, choose a password, and scan that person's authenticator code too (a second entry in the same phone app).

## 9. The demo customer
```bash
cd ~ && $M entitlement draft --edition business --tenant demo --out demo-payload.json
$M entitlement sign --payload demo-payload.json --key-id ent-local-1 --private-key /etc/erp/keys/ent-private.pem --out demo-entitlement.json
$M tenant provision --code demo --name "Demo Company" --host demo.erp.local --region pk-1 --country PK --currency PKR --size-profile sme \
  --cluster main --legal-name "Demo Company (Private) Limited" --admin-email hr.admin@erp.local --admin-name "Demo HR Admin" \
  --entitlement demo-entitlement.json --as prov@erp.local --otp <6-digit code of prov@erp.local from the phone app>
```
The customer's first administrator gets an activation link by e-mail: `grep -o 'https://[^ ]*activate[^ ]*' ~/mails/*.eml | tail -1`, again changed to
`http://demo.erp.local:5080/activate?...`. Wait 30 seconds after provisioning: the API learns new host names within its host cache time.

## 10. Check, then accept
```bash
/opt/erp/erp-1.0.0/deploy/smoke.sh --url http://127.0.0.1:5080 --console console.erp.local --customer demo.erp.local
```
It must report `0 check(s) failed`. Then follow `docs/release/acceptance-script-1.0.md` at `http://demo.erp.local:5080`, and for the cross-customer check (step 20)
make a second customer (repeat step 9 with another code and host name and add the host to the Windows hosts file).

## Problems seen
- API log says `Permission denied`: the release is under a private folder (your home). Use `/opt` (step 4).
- Uploads fail with a scan error: ClamAV is not running on port 3310 (`sudo systemctl status clamav-daemon`; the signature download in step 2 must have worked).
- PDFs (letters, payslips) fail: Chrome is missing; check `/usr/bin/google-chrome` exists.
- Logs: `/var/lib/erp/logs/api.log` and `worker.log`.
