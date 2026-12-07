namespace ChatGptBridge.LocalRouter;

/// <summary>The browser validates the fragment and launches the Desktop without passing the invitation.</summary>
public static class ActivationEndpoints
{
    public static void Map(WebApplication app,RouterOptions options)
    {
        if(string.IsNullOrEmpty(options.PublicBaseUrl))return;
        app.MapGet("/activate",(HttpContext context)=>
        {
            if(context.Request.QueryString.HasValue)return Results.BadRequest("Activation credentials must remain in the URL fragment.");
            context.Response.Headers["Content-Security-Policy"]="default-src 'none'; script-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            return Results.Content(Page,"text/html; charset=utf-8");
        });
        app.MapGet("/activate.js",(HttpContext context)=>context.Request.QueryString.HasValue
            ?Results.BadRequest():Results.Content(Script,"text/javascript; charset=utf-8"));
    }

    private const string Page="""
        <!doctype html><html lang="ko"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>ChatGptBridge 직원 활성화</title>
        <h1>ChatGptBridge 직원 활성화</h1>
        <p>Desktop을 설치한 뒤 아래 버튼으로 프로그램을 열고, 받은 원래 활성화 링크를 앱에 붙여넣으세요.</p>
        <p id="status" role="status">활성화 링크를 확인하고 있습니다.</p>
        <button id="launch" type="button" disabled>설치된 ChatGptBridge 열기</button>
        <p>프로그램이 열리지 않으면 ChatGptBridge를 직접 실행해 ‘활성화 링크 입력’에 회사에서 받은 원래 링크를 붙여넣으세요.</p>
        <p>이 링크는 직원 한 명과 PC 한 대를 등록하는 일회성 정보입니다. ChatGPT 채팅에 보내지 마세요.</p>
        <script src="/activate.js" defer></script></html>
        """;
    private const string Script="""
        'use strict';
        const statusElement=document.getElementById('status');
        const launch=document.getElementById('launch');
        try {
          const params=new URLSearchParams(location.hash.slice(1));
          const keys=[...params.keys()];
          if(keys.length!==3||new Set(keys).size!==3||keys.some(k=>!['ticket','employee','expires'].includes(k)))throw new Error();
          const ticket=params.get('ticket'),employee=params.get('employee'),expires=params.get('expires');
          if(!/^[a-f0-9]{64}$/.test(ticket)||!/^[-_A-Za-z0-9]{1,64}$/.test(employee)||!/^\d{1,12}$/.test(expires)||Number(expires)*1000<=Date.now())throw new Error();
          const link='chatgptbridge://open';
          statusElement.textContent='직원 '+employee+'의 PC를 등록합니다. 유효기간: '+new Date(Number(expires)*1000).toLocaleString();
          launch.disabled=false;
          launch.addEventListener('click',()=>{location.href=link;});
        } catch {
          statusElement.textContent='활성화 링크가 잘못되었거나 만료되었습니다. 관리자에게 새 링크를 받으세요.';
        }
        """;
}
