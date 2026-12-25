// 產生 MacroDroid（Android 自動化 App）的巨集檔：收到「LINE錢包」的通知就送到 POST /inbox。
// 在手機上打開檔案就會匯入，不用自己填網址和金鑰。檔案在瀏覽器裡產生，金鑰不會再經過網路。
// 格式照 MacroDroid 自己匯出的檔案；{…} 是它的變數，見 https://wiki.macrodroid.com/wiki/index.php/Trigger:_Notification

const LINE_PACKAGE = 'jp.naver.line.android';

/** 這支手機的瀏覽器：測試通知是它跳的，所以巨集也要看它的通知。在電腦上下載時不知道手機用哪個，當作 Chrome */
export function phoneBrowser(userAgent = navigator.userAgent) {
  if (/SamsungBrowser/.test(userAgent)) return { name: '三星網際網路', package: 'com.sec.android.app.sbrowser' };
  if (/EdgA/.test(userAgent)) return { name: 'Edge', package: 'com.microsoft.emmx' };
  if (/Android.*Firefox/.test(userAgent)) return { name: 'Firefox', package: 'org.mozilla.firefox' };
  return { name: 'Chrome', package: 'com.android.chrome' };
}

const newId = () => -(Math.floor(Math.random() * Number.MAX_SAFE_INTEGER) + 1);   // 匯入時 MacroDroid 會再換成自己的
const common = (type) => ({ disableLogging: false, m_SIGUID: newId(), m_classType: type, m_comment: '', m_constraintList: [], m_isDisabled: false, m_isOrCondition: false });

export function macroFile(url, token, browser = phoneBrowser()) {
  const trigger = {
    enableRegex: false, ignoreCase: true, m_applicationNameList: ['LINE', browser.name], m_packageNameList: [LINE_PACKAGE, browser.package],
    m_exactMatch: false, m_excludeApps: false, m_excludes: false, m_ignoreOngoing: false, m_option: 0, m_soundOption: 0,
    m_supressMultiples: true,
    m_textContent: 'LINE錢包',   // 標題或內文有這幾個字才送，一般聊天不會送出去
    matchOptionMessage: 0, matchOptionTitle: 0, separateTitleAndMessage: false,
    ...common('NotificationTrigger'),
  };
  const send = {
    requestConfig: {
      urlToOpen: url, requestType: 1, contentType: 'text/plain', contentBodySource: 0,
      contentBodyText: '{not_title}\n{notification}\n{not_text_big}',
      headerParams: [{ paramName: 'Authorization', paramValue: `Bearer ${token}` }],
      queryParams: [{ paramName: 'at', paramValue: '{not_timestamp}' }],
      requestTimeOutSeconds: 30, maxTotalDurationSeconds: 3600, followRedirects: false, blockNextAction: false, prettifyJson: false,
      allowAnyCertificate: false, basicAuthEnabled: false, basicAuthUsername: '', basicAuthPassword: '',
      clientCertEnabled: false, clientCertKeyStoreDisplayName: '', clientCertKeyStoreUri: '', clientCertPassword: '',
      proxyEnabled: false, proxyHost: '', proxyPort: 8080, proxyType: 0,
      allFilesAccessPath: '', useAllFilesAccess: false, localFileUri: '', useLocalFileUri: false, useStaticContentBodyFile: true,
      contentBodyDynamicFileName: '', contentBodyFileDisplayName: '', contentBodyFileUri: '', contentBodyFolderDisplayName: '', contentBodyFolderUri: '',
      saveResponseType: 0, saveResponseAllFilesAccessPath: '', saveResponseFileName: '', saveResponseFolderPathDisplayName: '',
      saveResponseFolderPathUri: '', saveResponseUseAllFilesAccess: false, saveReturnCodeToVariable: false, saveReturnHeadersToVariable: false,
    },
    ...common('HttpRequestAction'),
  };
  return JSON.stringify({
    globalVariables: [],
    macro: {
      aiGenerated: 0, breakpoints: [], disabledTimestamp: 0, exportedActionBlocks: [], forceEvenIfNotEnabledTimestamp: 0,
      isActionBlock: false, isExtra: false, isFavourite: false, lastEditedTimestamp: Date.now(), localVariables: [], localVarsAlphabetical: true,
      m_GUID: newId(), m_name: 'SplitBill：LINE Pay 待確認', m_category: 'Uncategorized', m_completed: true,
      m_description: '收到 LINE錢包 的通知時，送到 SplitBill 變成待確認。裡面有你的金鑰，不要分享給別人。', m_descriptionOpen: false,
      m_enabled: true, m_excludeLog: false, m_headingColor: 0, m_isOrCondition: false,
      m_triggerList: [trigger], m_actionList: [send], m_constraintList: [],
    },
    macroExportVersion: 1,
  }, null, 2);
}
