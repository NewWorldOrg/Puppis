# Puppis

日本のテレビ放送のチューナーを動かす driver です。
選局し、B-CAS カードでスクランブルを解いて録画を書き、ライブの映像を渡します。
録画システムの [Carina](https://github.com/NewWorldOrg/Carina) が、Unix ドメインソケット越しにこれを使います。

録画システムとして立てるなら、[Pyxis](https://github.com/NewWorldOrg/Pyxis) を使ってください。

## 動かす

```bash
docker run -d --privileged \
  -e PUPPIS_DRIVER_CONFIG=/etc/puppis/driver.json \
  -e PUPPIS_DRIVER_STATE=/var/lib/puppis \
  -v ./driver.json:/etc/puppis/driver.json:ro \
  -v driver-state:/var/lib/puppis \
  -v /run/pcscd:/run/pcscd:ro \
  -v driver-run:/run/carina \
  -v /srv/recordings:/srv/recordings \
  --device /dev/dvb/adapter0 \
  ghcr.io/newworldorg/puppis:v0.10.1
```

`/run/carina` は Carina と同じボリュームにします。
録画中に止めると、録画が終わるまで待ってから止まります。
`stop_grace_period` は `shutdownGraceHours` より長くし、再起動ポリシーに `on-failure` は使わないでください。

## 設定

`PUPPIS_DRIVER_CONFIG` が指す `driver.json` に書きます。

| キー | 内容 |
| --- | --- |
| `tuner.backend` | `dvb`、`usb`(CECH-ZD1 と PIX-DT295)、`fake`(擬似チューナー)のどれか。必須 |
| `devices` | チューナーの一覧。`id`・`kind`(`terrestrial` か `satellite`)・`devicePath`・`enabled` |
| `outputRoots` | 録画の保存先。`name` と `path` の組を 1 つ以上 |
| `disksFolder` | 録画に使うディスクを探すフォルダ。このすぐ下にマウントしたディスクを見つける。ネットワーク越しのディスクと FUSE でマウントしたものには対応していない。`disksFolder` を書いたときは、`outputRoots` の `path` と同じ場所・その中・その外側にはできない。既定は `/srv/disks` |
| `socketPath` | ソケットのパス。既定は `/run/carina/driver.sock` |
| `socketGroupId` | ソケットの所有グループ。既定は 10001 |
| `shutdownGraceHours` | 止めるときに録画の終わりを待つ上限。既定は 6 時間 |
| `name` | 画面に出すこの機械の名前。無ければ「この機械」 |
| `tuner.measureWhileIdle` | 空いているチューナーで受信の強さを測るか。既定は `true` |
| `PUPPIS_DRIVER_STATE`(環境変数) | 受信の記録(`reception.json`)とログを残すディレクトリ。無ければメモリにだけ持つ |

`devicePath` は、DVB なら `/dev/dvb/adapter0/frontend0`、USB なら `/dev/bus/usb/` の下のデバイスノードです。

同じ局を受けられるチューナーが複数空いているときは、受信の記録が良いものを使います。

### PIX-DT295

- 1 台で受けるのは、`kind` に書いた地上波か衛星のどちらか一方
- アンテナに給電しないので、衛星では外からの給電が要る。衛星は実機で未確認
- 本体のスロットのカードを使うのは、その PIX-DT295 だけ
- 電源を入れたあと別のソフトで使ったものは、抜いて挿し直す

### カードの貸し借り

カードを挿した機械の driver が、LAN の中の別の driver にスクランブルの鍵を貸せます。

| キー | 内容 |
| --- | --- |
| `cardLending.lend.address` / `port` | 貸し手が待ち受けるアドレスとポート。既定のポートは 40772 |
| `cardLending.lend.hostNames` | 貸し手の名前。借り手はこのどれかを名乗る |
| `cardLending.borrow.address` / `port` / `hostName` | 借り手から見た貸し手 |
| `cardLending.*.keyFile` | 共通鍵のファイル。`openssl rand -base64 48` などで作り、所有者だけが読めるようにする |

このポートはインターネットに出さないでください。

## パッケージ

ソケットの取り決めを `Puppis.Contracts` として nuget.org に出しています。
版はイメージと同じです。

## 開発

```bash
task up            # 擬似チューナーの driver
task probe:driver  # ヘルスチェック
```

ビルド、テスト、lint のコマンドは `CLAUDE.md` にあります。

## ライセンス

AGPL-3.0-only です。
同梱したソフトウェアのライセンスは `THIRD-PARTY-NOTICES.md` にあります。
