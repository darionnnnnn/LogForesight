/**
 * 詢問 AI 的預設提問：每頁各一組，點了直接送出。用詞全部集中在這裡，要增刪改只看這一份。
 *
 * 鍵是頁面模組的檔名。page＝問這頁、manual＝問操作、find＝找資料；沒寫的用 DEFAULTS。
 * 一句寫成 { text, needs } 時，只有具備該能力的人看得到——做不到的事不要引導他去問。
 */
const DEFAULTS = {
    page: [],
    manual: ['這一頁怎麼用？', '這一頁的顏色和標記代表什麼？'],
    find: ['上週高風險的問題', '昨天還沒處理的安全問題']
};

const PROMPTS = {
    'dashboard': {
        page: ['今天最該先看什麼？', '跟平常比，哪裡變多了？'],
        manual: ['優先度分數是怎麼算的？', '卡片上的台數怎麼跟清單加起來不一樣？']
    },
    'records': {
        page: ['這些問題裡哪一個最嚴重？', '影響最多主機的是哪一個？'],
        manual: ['四種檢視視角差在哪裡？', { text: '怎麼讓某個問題不要再出現？', needs: 'Assign' }, '「vs 基準」是什麼意思？'],
        find: ['上週高風險的問題', '昨天還沒處理的安全問題', '最近 7 天磁碟相關的問題']
    },
    'record-detail': {
        page: ['這天最該先處理哪一個？', '這些問題彼此有關聯嗎？', '接下來要查什麼？'],
        manual: ['處理狀態要怎麼更新？', '資料完整性是什麼意思？']
    },
    'work-order-detail': {
        page: ['這個問題是什麼意思？', '我該先做什麼？', '同一個問題以前怎麼處理的？'],
        manual: [{ text: '修好了，處理結果要怎麼更新？', needs: 'Handle' }, { text: '我處理不了，要怎麼往上報？', needs: 'Handle' }, '「觀察中」是什麼意思？', '交辦單的期限過了會怎樣？']
    },
    'handler-detail': {
        manual: [{ text: '修好了，處理結果要怎麼更新？', needs: 'Handle' }, '找不到我的交辦單怎麼辦？', '一次可以回覆很多台嗎？']
    },
    'work-orders': {
        manual: [{ text: '怎麼把一個人手上的單換給別人？', needs: 'Assign' }, { text: '沒人接的問題要怎麼派出去？', needs: 'Assign' }, '逾期是怎麼算的？', '交辦單有哪些狀態？']
    },
    'permission-changes': {
        manual: ['什麼情況要標記為可疑？', '怎麼一次確認很多筆？', '八種異動類別差在哪裡？']
    },
    'reports': {
        page: ['這段期間的重點是什麼？', '跟前一期比，變好還是變差？'],
        manual: ['怎麼印出來或下載？', '「未結案風險日」是什麼意思？']
    },
    'runs': {
        manual: ['現在的警示要怎麼處理？', '哪幾天的資料沒抓到，要怎麼補？', 'AI 分析為什麼一直沒有跑？']
    },
    'health': {
        manual: ['現在的警示要怎麼處理？', '背景工作失敗了要看哪裡？']
    },
    'audit': {
        manual: ['「被拒」是什麼意思？', '怎麼查某個人改過什麼？'],
        find: ['昨天登入失敗的紀錄', '上週誰改過設定？']
    },
    'help-manual': {
        manual: ['怎麼看今天有沒有風險？', '高風險是怎麼判定的？', { text: '修好了，處理結果要怎麼更新？', needs: 'Handle' }, 'AI 沒有回應怎麼辦？']
    },
    'hosts': {
        manual: ['主機改名或重灌後，舊的紀錄還在嗎？', '怎麼設定主機負責人？', '主機分級有什麼用？']
    },
    'host-detail': {
        manual: ['這台主機的交辦在哪裡看？', '主機分級有什麼用？']
    },
    'groups': {
        manual: ['怎麼讓某個群組看到某些主機？', '功能能力和可見範圍差在哪裡？']
    },
    'users': {
        manual: ['停用帳號會影響什麼？', '各種角色能做什麼？']
    },
    'user-detail': {
        manual: ['各種角色能做什麼？', '功能能力和可見範圍差在哪裡？']
    },
    'rules': {
        manual: ['規則的比對順序怎麼決定？', '停用規則和抑制告警差在哪裡？', '我改過的內建規則，升級後會怎樣？']
    },
    'issue-owners': {
        manual: ['問題負責人是做什麼的？', '靜音到期之後會怎樣？']
    },
    'imports': {
        manual: ['負責人 CSV 的格式是什麼？', '匯入會蓋掉原本的負責人嗎？']
    },
    'netiq': {
        manual: ['怎麼掃描並匯入新主機？', '連線失敗要先查什麼？']
    },
    'prtg-admin': {
        manual: ['PRTG 要怎麼開始啟用？', '主機沒有對應到要怎麼辦？', '資源守門是什麼？']
    },
    'settings': {
        manual: ['AI 服務要怎麼設定？', '收不到通知信要檢查什麼？', '資料保留天數怎麼設？']
    },
    'setup': {
        manual: ['AI 服務要怎麼設定？', 'AD 驗證要怎麼設定？']
    }
};

/** 這一頁、這個分頁、這個人看得到的預設提問 */
export function promptsFor(code, mode, capabilities = []) {
    return (PROMPTS[code]?.[mode] ?? DEFAULTS[mode])
        .filter(prompt => !prompt.needs || capabilities.includes(prompt.needs))
        .map(prompt => prompt.text ?? prompt);
}
