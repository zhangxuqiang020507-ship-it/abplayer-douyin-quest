#Requires -Version 7.0
# Offline regression checks against Unity's managed assembly and its bundled Json.NET.
param([Parameter(Mandatory)][string]$Assembly)
$ErrorActionPreference = 'Stop'
$asm = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Resolve-Path $Assembly).Path))
$type = $asm.GetType('ABPlayer.DouyinClient', $true)
$flags = [Reflection.BindingFlags]'NonPublic, Static'
$id = '1234567890123456789'
$videoId = $type.GetMethod('VideoId', $flags)
foreach ($url in @($id, "https://www.douyin.com/video/$id", "https://www.iesdouyin.com/share/video/$id/?a=b")) {
    if ($videoId.Invoke($null, @($url)) -ne $id) { throw 'Missing work ID' }
}
foreach ($url in @('https://www.douyin.com/jingxuan', "https://other.invalid/video/$id", '1234')) {
    if ($videoId.Invoke($null, @($url))) { throw 'Invalid work ID accepted' }
}
$clearCache = $type.GetMethod('ClearMetaCacheForTests', $flags)
$clearCache.Invoke($null, @())
$rows = '[{"id":"1234567890123456789","title":"Test","cover":"https://other.invalid/a.jpg"},{"id":"1234567890123456789","author":"@AuthorA"},{"id":"invalid"}]'
$page = $type.GetMethod('Cards',$flags).Invoke($null,@($rows))
if ($page.Items.Count -ne 1 -or $page.Items[0].Cover -or $page.Items[0].Source -ne 'douyin' -or
    $page.Items[0].Title -ne 'Test' -or $page.Items[0].Author -ne 'AuthorA') {
    throw 'Card filtering or same-ID merge failed'
}
$idB = '1234567890123456790'
$sparsePage = $type.GetMethod('Cards',$flags).Invoke($null,@('[{"id":"'+$idB+'"}]'))
if ($sparsePage.Items.Count -ne 1 -or $sparsePage.Items[0].Title -ne '无标题' -or $sparsePage.Items[0].Author -ne '未知作者') {
    throw 'Expected clear fallback title/author for missing fields'
}
$mergeMethod = $type.GetMethods($flags) | Where-Object { $_.Name -eq 'MergeMetadata' -and $_.GetParameters().Count -eq 6 } | Select-Object -First 1
$changed = $mergeMethod.Invoke($null, @($sparsePage.Items[0], '真实标题B', '作者B', 'https://p3.douyinpic.com/b.jpg', [single]12.5, $false))
if (!$changed -or $sparsePage.Items[0].Title -ne '真实标题B' -or $sparsePage.Items[0].Author -ne '作者B') {
    throw 'Expected enrichment to fill placeholder metadata'
}
$overwriteAttempt = $mergeMethod.Invoke($null, @($sparsePage.Items[0], '', '抖音', '', [single]0, $false))
if ($overwriteAttempt -or $sparsePage.Items[0].Title -ne '真实标题B' -or $sparsePage.Items[0].Author -ne '作者B') {
    throw 'Empty or placeholder metadata must not overwrite real data'
}
$reloadedB = $type.GetMethod('Cards',$flags).Invoke($null,@('[{"id":"'+$idB+'"}]'))
if ($reloadedB.Items[0].Title -ne '真实标题B' -or $reloadedB.Items[0].Author -ne '作者B') {
    throw 'Cached metadata should hydrate subsequent cards by work ID without cross-talk'
}
$fixture = '<script>window._ROUTER_DATA = {"loaderData":{"video_layout":null,"video_(id)/page":{"videoInfoRes":{"status_code":0,"item_list":[{"aweme_id":"1234567890123456789","desc":"Test","author":{"nickname":"ShareNick","avatar_thumb":{"url_list":["https://p3.douyinpic.com/avatar.jpg"]}},"video":{"duration":15302,"play_addr":{"url_list":["https://aweme.snssdk.com/aweme/v1/playwm/?video_id=fixture"]}}}]}}}}</script>'
$parse = $type.GetMethod('ParseShare',$flags)
$call = [object[]]@($fixture,$id,$null)
$track = $parse.Invoke($null,$call)
if (!$track.HasVideo -or $track.AllowPcRtx3D -or $track.MimeType -ne 'video/mp4' -or
    $track.PrimaryVideoUrl -cne 'https://aweme.snssdk.com/aweme/v1/playwm/?video_id=fixture' -or
    [math]::Abs($track.DurationSeconds - 15.302) -gt 0.001 -or
    $call[2].Author -ne 'ShareNick' -or $track.Author -ne 'ShareNick' -or
    $call[2].Avatar -ne 'https://p3.douyinpic.com/avatar.jpg' -or $track.AuthorAvatarUrl -ne 'https://p3.douyinpic.com/avatar.jpg' -or
    $call[2].CanonicalKey -ne $page.Items[0].CanonicalKey) { throw 'Public share playback mismatch' }
if ($reloadedB.Items[0].Title -ne '真实标题B' -or $reloadedB.Items[0].Author -ne '作者B') {
    throw 'Cross-item contamination detected between work A and work B'
}
$liveRows = '[{"id":"live:123456789","title":"音乐直播间","author":"主播A","cover":"https://p3.douyinpic.com/live.jpg"}]'
$livePage = $type.GetMethod('Cards',$flags).Invoke($null,@($liveRows))
if ($livePage.Items.Count -ne 1 -or $livePage.Items[0].Uri -ne 'https://live.douyin.com/123456789' -or $livePage.Items[0].Title -ne '音乐直播间') {
    throw 'Live room card parsing failed'
}
$liveHtml = '{"room":{"title":"晚间直播","owner":{"nickname":"主播A"},"web_stream_url":{"hls_pull_url_map":{"FULL_HD1":"https:\/\/pull-hls-l11.douyincdn.com\/stage\/stream-123.m3u8?k=1"}}}}'
$parseLive = $type.GetMethod('ParseLiveRoom', $flags)
$liveCall = [object[]]@($liveHtml, '123456789', $null)
$liveDesc = $parseLive.Invoke($null, $liveCall)
if (!$liveDesc.HasVideo -or $liveDesc.Seekable -or $liveDesc.MimeType -ne 'application/x-mpegURL' -or $liveCall[2].Author -ne '主播A') {
    throw 'Live room HLS parsing failed'
}
$webpLiveRows = '[{"id":"live:123456789","title":"WebP封面直播间","author":"主播B","cover":"https://p3-webcast-sign.douyinpic.com/image-cut-tos-priv/abc~tplv-qz53dukwul-common-resize:400:400.webp?from=1"}]'
$webpLivePage = $type.GetMethod('Cards',$flags).Invoke($null,@($webpLiveRows))
if ($webpLivePage.Items.Count -ne 1 -or $webpLivePage.Items[0].Cover -notmatch '\.webp') {
    throw 'WebP live room cover should be preserved'
}
$clearCache.Invoke($null, @())
$markWatched = $type.GetMethod('MarkVideoWatched', $flags)
$isWatched = $type.GetMethod('IsWatched', $flags)
$markWatched.Invoke($null, @($id))
if (!$isWatched.Invoke($null, @($id))) {
    throw 'MarkVideoWatched offline tracking failed'
}
foreach ($bad in @(
    $fixture.Replace('status_code":0','status_code":1')
    $fixture.Replace('https://','http://')
    $fixture.Replace('aweme.snssdk.com','aweme.snssdk.com.invalid')
    $fixture.Replace($id,'2234567890123456789')
    $fixture.Replace('"desc":','"images":[{}],"desc":')
    '<html>Login</html>'
)) {
    $call = [object[]]@($bad,$id,$null)
    $result = $parse.Invoke($null,$call)
    if ($result.HasVideo -or $call[2] -or !$result.Error) { throw 'Expected unavailable work' }
}
Write-Host 'PASS: work IDs, deduplicated cards, null layout, native playback, restricted and invalid responses.'
