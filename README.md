# Import Guard

.unitypackageに入っているスクリプトやDLLを、コンパイルの前に保留するUnityエディタ拡張です。
確認して「追加」を押すまで、プロジェクトには入れないようにします。
Unity 2022.3（2022.3.22f1で確認）とWindowsに対応しています。

## 入れ方

VCCの「Settings」→「Packages」→「Add Repository」に次のURLを入れ、プロジェクトの「Manage Project」で「Import Guard」を追加します。

```
https://roseu7.github.io/import-guard/index.json
```

VCCに追加するのはこのURLだけにしてください。
ほかの場所で配られているものは、中身が書き換えられているおそれがあります。
[BOOTH](https://rosmoire.booth.pm/items/9287144)でも、VCCへの追加とVPAIでの導入に使うファイルを無料で配っています。

## 使い方

普段どおりに.unitypackageを読み込みます。
保留したものがあると「パッケージの保留」ウィンドウが開きます。
配布元と中身を確認して、問題がなければ「追加」、心当たりがなければ「削除」を押してください。
ウィンドウはメニューの「Tools」→「パッケージの保留」からも開けます。

## 注意点

- VCCやPackage Managerで入れるパッケージ、Assetsへ直接コピーしたスクリプト、すでに入っているスクリプトの動作は止められません。
- 中身の良し悪しは判断しません。追加するかどうかは、配布元と中身を見て決めてください。
- Unityの内部の挙動（`Temp/Export Package`への展開）に頼っているため、Unityのバージョンが変わると動かないことがあります（Unity 6は未確認）。
- 日本語名の.unitypackageは、Unity自体が展開に失敗することがあります。ファイル名を半角英数字に変えてから読み込んでください。
- VPAIの導入用.unitypackageも中のDLLを保留します。追加してVPAIの確認画面が出たら、リポジトリのURLが配布元の案内と同じか確認してから「Install」を押してください。

仕組みと設計の考え方は[DESIGN.md](DESIGN.md)にあります。

## ライセンス

[MIT License](LICENSE)
