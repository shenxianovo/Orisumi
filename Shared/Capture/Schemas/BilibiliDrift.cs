namespace Orisumi.Capture.Schemas;

public static partial class DriftSchemas
{
    public static DriftPolicy.Declared Bilibili { get; } = BilibiliPolicy();

    private static DriftPolicy.Declared BilibiliPolicy()
    {
        var variants = new List<Variant>();
        static string[] Keys(string names) => names.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        void Capture(string endpoint, string reason, string read = "", string ignored = "", string item = "", string extras = "")
        {
            variants.Add(new("endpoint", endpoint, reason, ["code", "data", "v_voucher"], ["message", "ttl", "msg", "result"]));
            variants.Add(new("data", endpoint, reason, Keys(read), Keys(ignored)));
            if (item.Length > 0) variants.Add(new("item", endpoint, reason, Keys(item), Keys(extras)));
        }
        void Ignore(string reason, params string[] endpoints) =>
            variants.AddRange(endpoints.Select(name => Variant.Ignore("endpoint", name, reason)));

        Capture("x.web-interface.nav", "Identify the logged-in viewer.", "isLogin mid uname",
            "ip_region legal_region vip_pay_type vip_theme_type allowance_count answer_status bcoin_show bilibili_link business_confirm email_verified face face_nft face_nft_type has_shop is_senior_member level_info login_url mobile_verified money moral official officialVerify pendant scores shop_url vip vipDueDate vipStatus vipType vip_avatar_subscript vip_label vip_nickname_color wallet wbi_img zone sys_notice is_jury is_senior_member_new name_render");
        Capture("x.web-interface.archive.relation", "Read absolute engagement and author relationship.",
            "attention favorite like coin", "season_fav dislike");
        Capture("x.web-interface.archive.like", "Record acknowledged likes and unlikes.", "", "toast");
        Capture("x.web-interface.coin.add", "Record coins spent and an accompanying like.", "like");
        Capture("x.web-interface.archive.like.triple", "Record the confirmed components of a triple.", "like coin fav multiply");
        Capture("x.v3.fav.resource.deal", "Record individual folder membership changes.", "", "prompt gaia_data toast ga_data success_num toast_msg");
        Capture("x.relation.modify", "Record follows and unfollows.");
        Capture("pgc.web.follow.add", "Record season follows.", "", "status toast");
        Capture("pgc.web.follow.del", "Record season unfollows.", "", "status toast");
        Capture("x.v2.reply.add", "Record the viewer's comment and its direct parent.", "rpid_str root_str parent_str reply",
            "rpid root parent dialog dialog_str success_action success_toast success_animation need_captcha url");
        Capture("x.v2.reply.del", "Record deleted comments.");
        Capture("x.web-interface.wbi.view.detail", "Resolve video metadata and parts.", "View Tags",
            "Card Related Reply HotShare Elec Staff Recommend Guide View_addition RequestPager Spec elec emergency guide hot_share is_hit_labour_day_activity module_ctrl participle query_tags replace_recommend view_addit");
        foreach (var name in new[] { "x.v2.reply.wbi.main", "x.v2.reply.reply" })
            Capture(name, "Cache potential reply parents in the page only.", "replies top top_replies",
                "cursor page config hots notice lottery vote note upper folder show_bvid callbacks control root effects up_selection assist blacklist",
                "rpid_str root_str parent_str oid type mid member content ctime replies",
                "rpid root parent dialog dialog_str count rcount floor state fansgrade attr like action folder up_action show_follow reply_control invisible track_info dynamic note_cvid note_cvid_str reply_card source is_note_up is_up_top is_top is_hot label_assist card_label top_replies assist dynamic_id_str mid_str oid_str");
        Capture("x.web-interface.history.cursor", "Read last viewing time and progress.", "list has_more", "cursor tab",
            "history title author_mid author_name duration view_at progress tag_name part_finish",
            "long_title cover covers uri videos author_face badge show_title new_desc is_finish is_fav kid tag_id business view_at_text live_status bvid total index ogv_info current favorite is_charge is_arc_pay");
        Capture("x.v3.fav.folder.created.list-all", "Read own folders and sizes.", "list", "count season",
            "id title attr media_count mid fid is_default", "fav_state state type ctime mtime cover intro upper cnt_info cover_type is_kid_playlist kid_playlist_desc");
        Capture("x.v3.fav.resource.list", "Read membership in the viewer's own folders.", "info medias", "has_more ttl",
            "id type title intro duration upper pubtime fav_time bvid", "attr cover page cnt_info link ctime bv_id season ogv badge first_cid ugc pay icon_font vt display_rank media_list_link");
        const string recent = "aid bvid title owner duration pubdate tname desc";
        const string videoExtras = "pic videos tid tid_v2 tname_v2 copyright ctime state attribute rights stat dynamic cid dimension short_link short_link_v2 first_frame pub_location progress badge badge_type coin_at like_at subtitle is_upower_exclusive elec_arc_info enable_vt vt_display vt desc_v2 attribute_v3 cover43 current_state global_state human_type_id inter_video ip mission_id pid_name_v2 pid_v2 resource_type season_id tidv2 tnamev2 up_from_v2";
        Capture("x.space.like.video", "Read recent likes on own profile.", "list", "count total page", recent, videoExtras);
        Capture("x.space.coin.video", "Read recent coins on own profile.", "list", "count total page", recent + " coins time", videoExtras);
        Capture("x.space.bangumi.follow.list", "Read followed seasons.", "list", "total pn ps",
            "season_id title evaluate", "media_id season_type season_type_name season_title cover areas styles is_finish is_started is_play new_ep total episodes rating badge badge_type badge_info link url_link stat summary progress both_follow first_ep publish_time follow_status rights subtitle square_cover mode area_owner badge_ep badge_infos can_watch config_attrs first_ep_info formal_ep_count horizontal_cover_16_10 horizontal_cover_16_9 is_new media_attr producers publish release_date_show renewal_time season_attr season_status season_version section series short_url subtitle_14 subtitle_25 total_count update_schedule url viewable_crowd_type");
        Capture("x.relation.followings", "Read followed accounts and source times.", "list", "total re_version",
            "mid mtime uname attribute", "face sign official_verify vip tag special contract_info face_nft face_nft_type name_render live_room follow_time handle nft_icon rec_reason track_id");
        foreach (var name in new[] { "x.msgfeed.reply", "x.msgfeed.at" })
            Capture(name, "Read incoming replies and mentions.", "items latest total", "cursor last_view_at unread",
                "id user counts item reply_time at_time", "is_multi has_next business_type card_type detail_title notification_time is_read");
        foreach (var name in new[] { "x.click-interface.click.web.h5", "x.click-interface.web.heartbeat",
                     "x.player.wbi.v2", "x.player.wbi.playurl" })
            Capture(name, "Use request identifiers to resolve the current video part.");

        Ignore("Comment likes or incoming likes.", "x.v2.reply.action", "x.msgfeed.like");
        Ignore("Playlist contents, subscriptions and duplicate folder views.", "x.v2.medialist.*", "x.v1.medialist.*",
            "x.v3.fav.folder.collected.list", "x.v3.fav.folder.season.show", "x.v3.fav.folder.created.list",
            "x.v3.fav.folder.list4navigate", "x.v3.fav.resource.list4navigate", "x.space.fav.nav");
        Ignore("Fans, groups, blocked users, counts and duplicate relationship lookups.", "x.relation.fans", "x.relation.fans.*",
            "x.relation.whispers", "x.relation.tag", "x.relation.tags", "x.relation.blacks", "x.relation.stat", "x.relation",
            "x.relation.relations", "x.web-interface.relation", "x.space.wbi.acc.relation", "x.web-interface.card");
        Ignore("Private messages, notifications and unread counts.", "message.x.sys-msg.*", "vc.session_svr.*", "vc.svr_sync.*",
            "vc.link_setting.*", "vc.x.im.web.*", "x.polymer.pc-electron.*");
        Ignore("Sharing, notes, games and resume prompts.", "x.web-interface.share.add", "x.note.*", "x.space.lastplaygame.v2",
            "x.web-interface.history.continuation", "x.v2.history.shadow");
        Ignore("Recommendations, search and feed navigation.", "x.web-interface.archive.related", "x.web-interface.wbi.index.*",
            "x.web-interface.index.*", "x.web-interface.wbi.search.*", "x.web-interface.suggest", "x.web-interface.dynamic.entrance",
            "x.polymer.web-dynamic.v1.feed.nav", "x.polymer.web-dynamic.v1.feed.space", "x.polymer.web-dynamic.v1.live-up", "x.polymer.web-space.home.seasons_series");
        Ignore("Profile widgets, counters and decorations.", "x.space.wbi.acc.info", "x.space.wbi.arc.search", "x.space.wbi.arc.list",
            "x.space.acc.info", "x.space.acc.tags", "x.space.upstat", "x.space.setting", "x.space.notice", "x.space.top.arc",
            "x.space.masterpiece", "x.space.channel.list", "x.space.tag.sub.list", "x.space.album.list", "x.space.navnum",
            "x.space.series.list", "x.space.wbi.navnum", "x.space.wbi.privacy", "x.space.v2.myinfo", "x.space.wbi.article", "x.space.reservation", "x.space.user.info", "x.space.arc.search",
            "x.web-interface.nav.*", "x.web-interface.iplocale", "bapis.bilibili.api.ticket.*", "x.member.*", "x.web-interface.view.*", "x.web-interface.archive.desc2",
            "x.v2.reply.subject.*", "x.activity.*", "x.activity_components.*", "x.emote.*", "x.sunflower.*");
        Ignore("Player resources, subtitles and other people's danmaku.", "x.player.so", "x.player.online.total",
            "x.player.videoshot", "x.player.pagy", "x.player.playurl", "x.player.wbi.videoshot", "x.player.wbi.pagy",
            "x.v2.dm.web.view", "x.v2.dm.web.config", "x.v2.dm.web.seg.so", "x.v2.dm.wbi.web.seg.so", "x.v2.dm.exposure", "x.v2.dm.list.so", "x.v2.dm.thumbup.stats", "x.v2.dm.filter.user",
            "x.v2.subtitle.*", "x.pd-proxy.*", "ogv.*");
        Ignore("Season decoration and counters.", "pgc.season.*", "pgc.view.*", "pgc.review.*", "pgc.web.season.home.top", "pgc.page.web.*", "pgc.player.web.*", "bangumi.sponsor.web_api.*", "x.web-interface.coin.today.exp");
        Ignore("Clock, risk checks and site configuration.", "x.click-interface.click.now", "x.internal.*", "x.kv-frontend.*",
            "x.web-frontend.*", "x.web-interface.broadcast.*", "x.web-interface.archive.custom.config", "x.product.*");
        Ignore("Uploading and managing the viewer's own videos.", "member.*", "studio.*", "message.api.tooltip.*", "x.up-contract.*");
        Ignore("Membership, ads, game and manga promotions.", "x.vip.*", "x.web-show.*", "le3-api.*", "manga.*");
        return new([.. variants], [], [
            new("media"), new("part"), new("user"), new("history_item"), new("engagement"), new("folder"),
            new("folder_item"), new("follow"), new("comment"), new("inbox_message", "kind"), new("playback"),
            new("action", "action"), new("list_read", "list"), new("sync")
        ]);
    }
}
