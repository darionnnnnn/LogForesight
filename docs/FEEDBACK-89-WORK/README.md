# 第 89 輪驗收工作檔

契約以 [FEEDBACK-89-PLAN.md](../FEEDBACK-89-PLAN.md) 為準，這裡只放驗收要用的檔案。

- `ui-acceptance.json`：54 個畫面情境，名稱都帶 `F89-` 前綴。跑法與注意事項見規劃第 10 節。
- `c5-mutation.json`：C5 的反例。對照情境應為 0，注入缺陷的情境應剛好紅 2 則。

實作時把情境併入 `LogForesight.Tests/tools/ui-scenarios.json`，並把前綴換成頁面名稱；收尾時移除這個資料夾。
