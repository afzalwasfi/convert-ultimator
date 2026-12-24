namespace ConvertUltimator.Core.Converters.Documents.Layout.Shapes;

/// <summary>
/// The ready-made shapes of Office, from the formulas of the DrawingML standard (ECMA-376), written shorter.
/// Each line is: name | usual values | formulas | text area | paths. "=name flipx" takes over another shape in a mirror, and "turned" swaps across and down.
/// A path may start with words that say how it is painted: nofill, nostroke, light, lighter, dark, darker, union, size:WIDTH,HEIGHT.
/// Angles count in 60000ths of a degree as in the standard; 90d stands for 90 degrees.
/// </summary>
internal static class PresetForms
{
    private const string AllShapes = """
        rect|||| M 0 0 L w 0 L w h L 0 h Z
        line|||| nofill M 0 0 L w h
        lineInv|||| nofill M 0 h L w 0
        straightConnector1|||| nofill M 0 0 L w h
        triangle|adj=50000|a=pin(0,adj,100000);x1=w*a/200000;x2=w*a/100000;x3=x1+w/2|x1 h/2 x3 h| M 0 h L x2 0 L w h Z
        rtTriangle|||w/12 h*7/12 w*7/12 h*11/12| M 0 h L 0 0 L w h Z
        diamond|||w/4 h/4 w*3/4 h*3/4| M 0 h/2 L w/2 0 L w h/2 L w/2 h Z
        parallelogram|adj=25000|m=100000*w/ss;a=pin(0,adj,m);x2=ss*a/100000;x5=w-x2;q=(1+5*a/m)/12|q*w q*h w-q*w h-q*h| M 0 h L x2 0 L w 0 L x5 h Z
        trapezoid|adj=25000|m=50000*w/ss;a=pin(0,adj,m);x2=ss*a/100000;x3=w-x2;il=w/3*a/m;it=h/3*a/m|il it w-il h| M 0 h L x2 0 L x3 0 L w h Z
        nonIsoscelesTrapezoid|adj1=25000 adj2=25000|m=50000*w/ss;a1=pin(0,adj1,m);a2=pin(0,adj2,m);x2=ss*a1/100000;x3=w-ss*a2/100000|w/3*a1/m h/3*max(a1,a2)/m w-w/3*a2/m h| M 0 h L x2 0 L x3 0 L w h Z
        pentagon|hf=105146 vf=110557|sw=w/2*hf/100000;sh=h/2*vf/100000;dx1=cos(sw,18d);dx2=cos(sw,306d);y1=sh-sin(sh,18d);y2=sh-sin(sh,306d);x1=hc-dx1;x2=hc-dx2;x3=hc+dx2;x4=hc+dx1|x2 y1*dx2/dx1 x3 y2| M x1 y1 L hc 0 L x4 y1 L x3 y2 L x2 y2 Z
        hexagon|adj=25000 vf=115470|m=50000*w/ss;a=pin(0,adj,m);sh=h/2*vf/100000;x1=ss*a/100000;x2=w-x1;dy=sin(sh,60d);y1=vc-dy;y2=vc+dy;q1=0-m/2;q2=a+q1;q3=if(q2,4,2);q4=if(q2,3,2);q5=if(q2,q1,0);q8=q3-(a+q5)/q1*q4|w*q8/24 h*q8/24 w-w*q8/24 h-h*q8/24| M 0 vc L x1 y1 L x2 y1 L w vc L x2 y2 L x1 y2 Z
        heptagon|hf=102572 vf=105210|sw=w/2*hf/100000;sh=h/2*vf/100000;dx1=sw*.97493;dx2=sw*.78183;dx3=sw*.43388;y1=sh-sh*.62349;y2=sh+sh*.22252;y3=sh+sh*.90097|hc-dx2 y1 hc+dx2 h-y1| M hc-dx1 y2 L hc-dx2 y1 L hc 0 L hc+dx2 y1 L hc+dx1 y2 L hc+dx3 y3 L hc-dx3 y3 Z
        octagon|adj=29289|a=pin(0,adj,50000);x1=ss*a/100000;x2=w-x1;y2=h-x1|x1/2 x1/2 w-x1/2 h-x1/2| M 0 x1 L x1 0 L x2 0 L w x1 L w y2 L x2 h L x1 h L 0 y2 Z
        decagon|vf=105146|sh=h/2*vf/100000;dx1=cos(w/2,36d);dx2=cos(w/2,72d);dy1=sin(sh,72d);dy2=sin(sh,36d);x1=hc-dx1;x2=hc-dx2;x3=hc+dx2;x4=hc+dx1;y1=vc-dy1;y2=vc-dy2;y3=vc+dy2;y4=vc+dy1|x1 y2 x4 y3| M 0 vc L x1 y2 L x2 y1 L x3 y1 L x4 y2 L w vc L x4 y3 L x3 y4 L x2 y4 L x1 y3 Z
        dodecagon||x1=w*2894/21600;x2=w*7906/21600;x3=w-x2;x4=w-x1;y1=h*2894/21600;y2=h*7906/21600;y3=h-y2;y4=h-y1|x1 y1 x4 y4| M 0 y2 L x1 y1 L x2 0 L x3 0 L x4 y1 L w y2 L w y3 L x4 y4 L x3 h L x2 h L x1 y4 L 0 y3 Z
        star4|adj=12500|a=pin(0,adj,50000);sx=cos(w/2*a/50000,45d);sy=sin(h/2*a/50000,45d)|hc-sx vc-sy hc+sx vc+sy| M 0 vc L hc-sx vc-sy L hc 0 L hc+sx vc-sy L w vc L hc+sx vc+sy L hc h L hc-sx vc+sy Z
        star5|adj=19098 hf=105146 vf=110557|a=pin(0,adj,50000);sw=w/2*hf/100000;sh=h/2*vf/100000;dx1=cos(sw,18d);dx2=cos(sw,306d);y1=sh-sin(sh,18d);y2=sh-sin(sh,306d);iw=sw*a/50000;ih=sh*a/50000;s1=cos(iw,342d);s2=cos(iw,54d);t1=sh-sin(ih,54d);t2=sh-sin(ih,342d);t3=sh+ih|hc-s1 t1 hc+s1 t3| M hc-dx1 y1 L hc-s2 t1 L hc 0 L hc+s2 t1 L hc+dx1 y1 L hc+s1 t2 L hc+dx2 y2 L hc t3 L hc-dx2 y2 L hc-s1 t2 Z
        star6|adj=28868 hf=115470|a=pin(0,adj,50000);sw=w/2*hf/100000;dx=cos(sw,30d);iw=sw*a/50000;ih=h/2*a/50000;sy=sin(ih,60d);s2=iw/2|hc-s2 vc-sy hc+s2 vc+sy| M hc-dx h/4 L hc-s2 vc-sy L hc 0 L hc+s2 vc-sy L hc+dx h/4 L hc+iw vc L hc+dx h*3/4 L hc+s2 vc+sy L hc h L hc-s2 vc+sy L hc-dx h*3/4 L hc-iw vc Z
        star7|adj=34601 hf=102572 vf=105210|a=pin(0,adj,50000);sw=w/2*hf/100000;sh=h/2*vf/100000;dx1=sw*.97493;dx2=sw*.78183;dx3=sw*.43388;y1=sh-sh*.62349;y2=sh+sh*.22252;y3=sh+sh*.90097;iw=sw*a/50000;ih=sh*a/50000;s1=iw*.97493;s2=iw*.78183;s3=iw*.43388;t1=sh-ih*.90097;t2=sh-ih*.22252;t3=sh+ih*.62349|hc-s2 t1 hc+s2 t3| M hc-dx1 y2 L hc-s1 t2 L hc-dx2 y1 L hc-s3 t1 L hc 0 L hc+s3 t1 L hc+dx2 y1 L hc+s1 t2 L hc+dx1 y2 L hc+s2 t3 L hc+dx3 y3 L hc sh+ih L hc-dx3 y3 L hc-s2 t3 Z
        star8|adj=37500|a=pin(0,adj,50000);iw=w/2*a/50000;ih=h/2*a/50000;sx=cos(iw,22.5d);sy=cos(ih,22.5d)|hc-sx vc-sy hc+sx vc+sy| STAR 8 w/2 iw ih
        star10|adj=42533 hf=105146|a=pin(0,adj,50000);sw=w/2*hf/100000;iw=sw*a/50000;ih=h/2*a/50000;sx=cos(iw,36d);sy=sin(ih,36d)|hc-sx vc-sy hc+sx vc+sy| STAR 10 sw iw ih
        star12|adj=37500|a=pin(0,adj,50000);iw=w/2*a/50000;ih=h/2*a/50000;sx=cos(iw,45d);sy=sin(ih,45d)|hc-sx vc-sy hc+sx vc+sy| STAR 12 w/2 iw ih
        star16|adj=37500|a=pin(0,adj,50000);iw=w/2*a/50000;ih=h/2*a/50000;sx=cos(iw,45d);sy=sin(ih,45d)|hc-sx vc-sy hc+sx vc+sy| STAR 16 w/2 iw ih
        star24|adj=37500|a=pin(0,adj,50000);iw=w/2*a/50000;ih=h/2*a/50000;sx=cos(iw,45d);sy=sin(ih,45d)|hc-sx vc-sy hc+sx vc+sy| STAR 24 w/2 iw ih
        star32|adj=37500|a=pin(0,adj,50000);iw=w/2*a/50000;ih=h/2*a/50000;sx=cos(iw,45d);sy=sin(ih,45d)|hc-sx vc-sy hc+sx vc+sy| STAR 32 w/2 iw ih
        roundRect|adj=16667|a=pin(0,adj,50000);x1=ss*a/100000;x2=w-x1;y2=h-x1;i=x1*.29289|i i w-i h-i| M 0 x1 A x1 x1 180d 90d L x2 0 A x1 x1 270d 90d L w y2 A x1 x1 0 90d L x1 h A x1 x1 90d 90d Z
        round1Rect|adj=16667|a=pin(0,adj,50000);d=ss*a/100000;x1=w-d|0 0 w-d*.29289 h| M 0 0 L x1 0 A d d 270d 90d L w h L 0 h Z
        round2SameRect|adj1=16667 adj2=0|c=ss*pin(0,adj1,50000)/100000;d=ss*pin(0,adj2,50000)/100000;il=max(c,d)*.29289|il c*.29289 w-il h-d*.29289| M c 0 L w-c 0 A c c 270d 90d L w h-d A d d 0 90d L d h A d d 90d 90d L 0 c A c c 180d 90d Z
        round2DiagRect|adj1=16667 adj2=0|c=ss*pin(0,adj1,50000)/100000;d=ss*pin(0,adj2,50000)/100000;i=max(c,d)*.29289|i i w-i h-i| M c 0 L w-d 0 A d d 270d 90d L w h-c A c c 0 90d L d h A d d 90d 90d L 0 c A c c 180d 90d Z
        snipRoundRect|adj1=16667 adj2=16667|c=ss*pin(0,adj1,50000)/100000;d=ss*pin(0,adj2,50000)/100000|c*.29289 c*.29289 w-d/2 h| M c 0 L w-d 0 L w d L w h L 0 h L 0 c A c c 180d 90d Z
        snip1Rect|adj=16667|d=ss*pin(0,adj,50000)/100000|0 d/2 w-d/2 h| M 0 0 L w-d 0 L w d L w h L 0 h Z
        snip2SameRect|adj1=16667 adj2=0|c=ss*pin(0,adj1,50000)/100000;d=ss*pin(0,adj2,50000)/100000;i=max(c,d)/2|i c/2 w-i h-d/2| M c 0 L w-c 0 L w c L w h-d L w-d h L d h L 0 h-d L 0 c Z
        snip2DiagRect|adj1=0 adj2=16667|c=ss*pin(0,adj1,50000)/100000;d=ss*pin(0,adj2,50000)/100000;i=max(c,d)/2|i i w-i h-i| M c 0 L w-d 0 L w d L w h-c L w-c h L d h L 0 h-d L 0 c Z
        plaque|adj=16667|x1=ss*pin(0,adj,50000)/100000;x2=w-x1;y2=h-x1;i=x1*.70711|i i w-i h-i| M 0 x1 A x1 x1 90d -90d L x2 0 A x1 x1 180d -90d L w y2 A x1 x1 270d -90d L x1 h A x1 x1 0 -90d Z
        ellipse||ix=cos(w/2,45d);iy=sin(h/2,45d)|hc-ix vc-iy hc+ix vc+iy| M 0 vc A w/2 h/2 180d 360d Z
        teardrop|adj=100000|a=pin(0,adj,200000);x1=hc+w/2*a/100000;y1=vc-h/2*a/100000;x2=(hc+x1)/2;y2=(vc+y1)/2;ix=cos(w/2,45d);iy=sin(h/2,45d)|hc-ix vc-iy hc+ix vc+iy| M 0 vc A w/2 h/2 180d 90d Q x2 0 x1 y1 Q w y2 w vc A w/2 h/2 0 180d Z
        homePlate|adj=50000|m=100000*w/ss;a=pin(0,adj,m);x1=w-ss*a/100000|0 0 (x1+w)/2 h| M 0 0 L x1 0 L w vc L x1 h L 0 h Z
        chevron|adj=50000|m=100000*w/ss;a=pin(0,adj,m);x1=ss*a/100000;x2=w-x1;d=x2-x1|if(d,x1,0) 0 if(d,x2,w) h| M 0 0 L x2 0 L w vc L x2 h L 0 h L x1 vc Z
        pieWedge|||w-cos(w,45d) h-sin(h,45d) w h| M 0 h A w h 180d 90d L w h Z
        pie|adj1=0 adj2=16200000|s=pin(0,adj1,21599999);e=pin(0,adj2,21599999);q=e-s;sw=if(q,q,q+360d);ix=cos(w/2,45d);iy=sin(h/2,45d)|hc-ix vc-iy hc+ix vc+iy| M hc+ellx(w/2,h/2,s) vc+elly(w/2,h/2,s) A w/2 h/2 s sw L hc vc Z
        chord|adj1=2700000 adj2=16200000|s=pin(0,adj1,21599999);e=pin(0,adj2,21599999);q=e-s;sw=if(q,q,q+360d);ix=cos(w/2,45d);iy=sin(h/2,45d)|hc-ix vc-iy hc+ix vc+iy| M hc+ellx(w/2,h/2,s) vc+elly(w/2,h/2,s) A w/2 h/2 s sw Z
        arc|adj1=16200000 adj2=0|s=pin(0,adj1,21599999);e=pin(0,adj2,21599999);q=e-s;sw=if(q,q,q+360d);x=hc+ellx(w/2,h/2,s);y=vc+elly(w/2,h/2,s)|| nostroke M x y A w/2 h/2 s sw L hc vc Z | nofill M x y A w/2 h/2 s sw
        blockArc|adj1=10800000 adj2=0 adj3=25000|s=pin(0,adj1,21599999);e=pin(0,adj2,21599999);q=e-s;sw=if(q,q,q+360d);d=ss*pin(0,adj3,50000)/100000;iw=w/2-d;ih=h/2-d|| M hc+ellx(w/2,h/2,s) vc+elly(w/2,h/2,s) A w/2 h/2 s sw L hc+ellx(iw,ih,e) vc+elly(iw,ih,e) A iw ih e 0-sw Z
        donut|adj=25000|d=ss*pin(0,adj,50000)/100000;iw=w/2-d;ih=h/2-d;ix=cos(w/2,45d);iy=sin(h/2,45d)|hc-ix vc-iy hc+ix vc+iy| M 0 vc A w/2 h/2 180d 360d Z M d vc A iw ih 180d -360d Z
        noSmoking|adj=18750|d=ss*pin(0,adj,50000)/100000;iw=w/2-d;ih=h/2-d;g=at2(w,h);n=iw*ih/mod(cos(ih,g),sin(iw,g),0);k=at2(n,d/2);sw=2*k-180d;s1=g-k;s2=s1-180d;ix=cos(w/2,45d);iy=sin(h/2,45d)|hc-ix vc-iy hc+ix vc+iy| M 0 vc A w/2 h/2 180d 360d Z M hc+ellx(iw,ih,s1) vc+elly(iw,ih,s1) A iw ih s1 sw Z M hc+ellx(iw,ih,s2) vc+elly(iw,ih,s2) A iw ih s2 sw Z
        rightArrow|adj1=50000 adj2=50000|m=100000*w/ss;a1=pin(0,adj1,100000);a2=pin(0,adj2,m);d=ss*a2/100000;x1=w-d;dy=h*a1/200000;y1=vc-dy;y2=vc+dy|0 y1 x1+y1*d/(h/2) y2| M 0 y1 L x1 y1 L x1 0 L w vc L x1 h L x1 y2 L 0 y2 Z
        leftArrow|=rightArrow flipx
        upArrow|=rightArrow turned flipy
        downArrow|=rightArrow turned
        leftRightArrow|adj1=50000 adj2=50000|m=50000*w/ss;a1=pin(0,adj1,100000);a2=pin(0,adj2,m);x2=ss*a2/100000;x3=w-x2;dy=h*a1/200000;y1=vc-dy;y2=vc+dy;d=y1*x2/(h/2)|x2-d y1 x3+d y2| M 0 vc L x2 0 L x2 y1 L x3 y1 L x3 0 L w vc L x3 h L x3 y2 L x2 y2 L x2 h Z
        upDownArrow|=leftRightArrow turned
        stripedRightArrow|adj1=50000 adj2=50000|m=84375*w/ss;a1=pin(0,adj1,100000);a2=pin(0,adj2,m);x4=ss*5/32;d=ss*a2/100000;x5=w-d;dy=h*a1/200000;y1=vc-dy;y2=vc+dy|x4 y1 w-dy*d/(h/2) y2| M 0 y1 L ss/32 y1 L ss/32 y2 L 0 y2 Z M ss/16 y1 L ss/8 y1 L ss/8 y2 L ss/16 y2 Z M x4 y1 L x5 y1 L x5 0 L w vc L x5 h L x5 y2 L x4 y2 Z
        notchedRightArrow|adj1=50000 adj2=50000|m=100000*w/ss;a1=pin(0,adj1,100000);a2=pin(0,adj2,m);d=ss*a2/100000;x2=w-d;dy=h*a1/200000;y1=vc-dy;y2=vc+dy;x1=dy*d/(h/2)|x1 y1 w-x1 y2| M 0 y1 L x2 y1 L x2 0 L w vc L x2 h L x2 y2 L 0 y2 L x1 vc Z
        bentUpArrow|adj1=25000 adj2=25000 adj3=25000|a1=pin(0,adj1,50000);a2=pin(0,adj2,50000);a3=pin(0,adj3,50000);y1=ss*a3/100000;x1=w-ss*a2/50000;x3=w-ss*a2/100000;d=ss*a1/200000;x2=x3-d;x4=x3+d;y2=h-ss*a1/100000|0 y2 x4 h| M 0 y2 L x2 y2 L x2 y1 L x1 y1 L x3 0 L w y1 L x4 y1 L x4 h L 0 h Z
        leftUpArrow|adj1=25000 adj2=25000 adj3=25000|a2=pin(0,adj2,50000);a1=pin(0,adj1,a2*2);a3=pin(0,adj3,100000-a2*2);x1=ss*a3/100000;d2=ss*a2/50000;x2=w-d2;y2=h-d2;d4=ss*a2/100000;x4=w-d4;y4=h-d4;d=ss*a1/200000|x1*d/d4 y4-d x4+d y4+d| M 0 y4 L x1 y2 L x1 y4-d L x4-d y4-d L x4-d x1 L x2 x1 L x4 0 L w x1 L x4+d x1 L x4+d y4+d L x1 y4+d L x1 h Z
        leftRightUpArrow|adj1=25000 adj2=25000 adj3=25000|a2=pin(0,adj2,50000);a1=pin(0,adj1,a2*2);a3=pin(0,adj3,(100000-a2*2)/2);x1=ss*a3/100000;d2=ss*a2/100000;d=ss*a1/200000;x6=w-x1;y2=h-d2*2;y4=h-d2;i=x1*d/d2|i y4-d w-i y4+d| M 0 y4 L x1 y2 L x1 y4-d L hc-d y4-d L hc-d x1 L hc-d2 x1 L hc 0 L hc+d2 x1 L hc+d x1 L hc+d y4-d L x6 y4-d L x6 y2 L w y4 L x6 h L x6 y4+d L x1 y4+d L x1 h Z
        quadArrow|adj1=22500 adj2=22500 adj3=22500|a2=pin(0,adj2,50000);a1=pin(0,adj1,a2*2);a3=pin(0,adj3,(100000-a2*2)/2);x1=ss*a3/100000;e=ss*a2/100000;d=ss*a1/200000;x6=w-x1;y6=h-x1;i=x1*d/e|i vc-d w-i vc+d| M 0 vc L x1 vc-e L x1 vc-d L hc-d vc-d L hc-d x1 L hc-e x1 L hc 0 L hc+e x1 L hc+d x1 L hc+d vc-d L x6 vc-d L x6 vc-e L w vc L x6 vc+e L x6 vc+d L hc+d vc+d L hc+d y6 L hc+e y6 L hc h L hc-e y6 L hc-d y6 L hc-d vc+d L x1 vc+d L x1 vc+e Z
        rightArrowCallout|adj1=25000 adj2=25000 adj3=25000 adj4=64977|a2=pin(0,adj2,50000*h/ss);a1=pin(0,adj1,a2*2);a3=pin(0,adj3,100000*w/ss);a4=pin(0,adj4,100000-a3*ss/w);e=ss*a2/100000;d=ss*a1/200000;x3=w-ss*a3/100000;x2=w*a4/100000|0 0 x2 h| M 0 0 L x2 0 L x2 vc-d L x3 vc-d L x3 vc-e L w vc L x3 vc+e L x3 vc+d L x2 vc+d L x2 h L 0 h Z
        leftArrowCallout|=rightArrowCallout flipx
        upArrowCallout|=rightArrowCallout turned flipy
        downArrowCallout|=rightArrowCallout turned
        leftRightArrowCallout|adj1=25000 adj2=25000 adj3=25000 adj4=48123|a2=pin(0,adj2,50000*h/ss);a1=pin(0,adj1,a2*2);a3=pin(0,adj3,50000*w/ss);a4=pin(0,adj4,100000-a3*ss/(w/2));e=ss*a2/100000;d=ss*a1/200000;x1=ss*a3/100000;x4=w-x1;k=w*a4/200000;x2=hc-k;x3=hc+k|x2 0 x3 h| M 0 vc L x1 vc-e L x1 vc-d L x2 vc-d L x2 0 L x3 0 L x3 vc-d L x4 vc-d L x4 vc-e L w vc L x4 vc+e L x4 vc+d L x3 vc+d L x3 h L x2 h L x2 vc+d L x1 vc+d L x1 vc+e Z
        upDownArrowCallout|=leftRightArrowCallout turned
        quadArrowCallout|adj1=18515 adj2=18515 adj3=18515 adj4=48123|a2=pin(0,adj2,50000);a1=pin(0,adj1,a2*2);a3=pin(0,adj3,50000-a2);a4=pin(a1,adj4,100000-a3*2);e=ss*a2/100000;d=ss*a1/200000;x1=ss*a3/100000;p=w*a4/200000;q=h*a4/200000;x8=w-x1;y8=h-x1|hc-p vc-q hc+p vc+q| M 0 vc L x1 vc-e L x1 vc-d L hc-p vc-d L hc-p vc-q L hc-d vc-q L hc-d x1 L hc-e x1 L hc 0 L hc+e x1 L hc+d x1 L hc+d vc-q L hc+p vc-q L hc+p vc-d L x8 vc-d L x8 vc-e L w vc L x8 vc+e L x8 vc+d L hc+p vc+d L hc+p vc+q L hc+d vc+q L hc+d y8 L hc+e y8 L hc h L hc-e y8 L hc-d y8 L hc-d vc+q L hc-p vc+q L hc-p vc+d L x1 vc+d L x1 vc+e Z
        bentArrow|adj1=25000 adj2=25000 adj3=25000 adj4=43750|a2=pin(0,adj2,50000);a1=pin(0,adj1,a2*2);a3=pin(0,adj3,50000);th=ss*a1/100000;aw=ss*a2/100000;dh=aw-th/2;x4=w-ss*a3/100000;bs=min(x4,h-dh);a4=pin(0,adj4,100000*bs/ss);bd=ss*a4/100000;b2=max(bd-th,0);y3=dh+th|| M 0 h L 0 dh+bd A bd bd 180d 90d L x4 dh L x4 0 L w aw L x4 y3+dh L x4 y3 L th+b2 y3 A b2 b2 270d -90d L th h Z
        uturnArrow|adj1=25000 adj2=25000 adj3=25000 adj4=43750 adj5=75000|a2=pin(0,adj2,25000);a1=pin(0,adj1,a2*2);a3=pin(0,adj3,(100000-a1*ss/h)*h/ss);a5=pin((a3+a1)*ss/h,adj5,100000);th=ss*a1/100000;aw=ss*a2/100000;dh=aw-th/2;y5=h*a5/100000;y4=y5-ss*a3/100000;x9=w-dh;bs=min(x9/2,y4);a4=pin(0,adj4,100000*bs/ss);bd=ss*a4/100000;b2=max(bd-th,0);x3=th+b2;x8=w-aw;x6=x8-aw;x7=x6+dh|| M 0 h L 0 bd A bd bd 180d 90d L x9-bd 0 A bd bd 270d 90d L x9 y4 L w y4 L x8 y5 L x6 y4 L x7 y4 L x7 x3 A b2 b2 0 -90d L x3 th A b2 b2 270d -90d L th h Z
        circularArrow|adj1=12500 adj2=1142319 adj3=20457681 adj4=10800000 adj5=12500|a5=pin(0,adj5,25000);a1=pin(0,adj1,a5*2);e=pin(1,adj3,21599999);s=pin(0,adj4,21599999);th=ss*a1/100000;k=ss*a5/100000;q=e-s;sw=if(q,q,q+360d);m1=w/2-k;m2=h/2-k;o1=m1+th/2;o2=m2+th/2;i1=m1-th/2;i2=m2-th/2;px=hc+ellx(m1,m2,e);py=vc+elly(m1,m2,e);ax=cos(k,e);ay=sin(k,e)|| M hc+ellx(o1,o2,s) vc+elly(o1,o2,s) A o1 o2 s sw L px+ax py+ay L hc+ellx(m1,m2,e+adj2) vc+elly(m1,m2,e+adj2) L px-ax py-ay L hc+ellx(i1,i2,e) vc+elly(i1,i2,e) A i1 i2 e 0-sw Z
        leftCircularArrow|adj1=12500 adj2=-1142319 adj3=1142319 adj4=10800000 adj5=12500|a5=pin(0,adj5,25000);a1=pin(0,adj1,a5*2);e=pin(1,adj3,21599999);s=pin(0,adj4,21599999);th=ss*a1/100000;k=ss*a5/100000;q=e-s;sw=if(q,q-360d,q);m1=w/2-k;m2=h/2-k;o1=m1+th/2;o2=m2+th/2;i1=m1-th/2;i2=m2-th/2;px=hc+ellx(m1,m2,e);py=vc+elly(m1,m2,e);ax=cos(k,e);ay=sin(k,e)|| M hc+ellx(o1,o2,s) vc+elly(o1,o2,s) A o1 o2 s sw L px+ax py+ay L hc+ellx(m1,m2,e+adj2) vc+elly(m1,m2,e+adj2) L px-ax py-ay L hc+ellx(i1,i2,e) vc+elly(i1,i2,e) A i1 i2 e 0-sw Z
        leftRightCircularArrow|adj1=12500 adj2=1142319 adj3=20457681 adj4=11942319 adj5=12500|a5=pin(0,adj5,25000);a1=pin(0,adj1,a5*2);e=pin(1,adj3,21599999);s=pin(0,adj4,21599999);th=ss*a1/100000;k=ss*a5/100000;q=e-s;sw=if(q,q,q+360d);m1=w/2-k;m2=h/2-k;o1=m1+th/2;o2=m2+th/2;i1=m1-th/2;i2=m2-th/2;px=hc+ellx(m1,m2,e);py=vc+elly(m1,m2,e);ax=cos(k,e);ay=sin(k,e);qx=hc+ellx(m1,m2,s);qy=vc+elly(m1,m2,s);bx=cos(k,s);by=sin(k,s)|| M hc+ellx(o1,o2,s) vc+elly(o1,o2,s) A o1 o2 s sw L px+ax py+ay L hc+ellx(m1,m2,e+adj2) vc+elly(m1,m2,e+adj2) L px-ax py-ay L hc+ellx(i1,i2,e) vc+elly(i1,i2,e) A i1 i2 e 0-sw L qx-bx qy-by L hc+ellx(m1,m2,s-adj2) vc+elly(m1,m2,s-adj2) L qx+bx qy+by Z
        curvedRightArrow|adj1=25000 adj2=50000 adj3=25000|a2=pin(0,adj2,50000*h/ss);a1=pin(0,adj1,a2);th=ss*a1/100000;aw=ss*a2/100000;hR=h/2-(th+aw)/4;q7=hR*2;idx=sqrt(q7*q7-th*th)*w/q7;a3=pin(0,adj3,100000*idx/ss);ah=ss*a3/100000;y3=hR+th;dy=sqrt(w*w-ah*ah)*hR/w;y5=hR+dy;y7=y3+dy;dh=(aw-th)/2;y4=y5-dh;y8=y7+dh;y6=h-aw/2;x1=w-ah;sw=at2(ah,dy);s=180d-sw;g=at2(idx,th/2);s2=g-90d|| nostroke M 0 hR A w hR 180d 0-sw L x1 y4 L w y6 L x1 y8 L x1 y7 A w hR s sw Z | nostroke dark M w th A w hR 270d s2 A w hR 180d-g 90d+g Z | nofill M 0 hR A w hR 180d 0-sw L x1 y4 L w y6 L x1 y8 L x1 y7 A w hR s sw L 0 hR A w hR 180d 90d L w th A w hR 270d s2
        curvedLeftArrow|=curvedRightArrow flipx
        curvedDownArrow|=curvedRightArrow turned
        curvedUpArrow|=curvedRightArrow turned flipy
        swooshArrow|adj1=25000 adj2=16667|a1=pin(1,adj1,75000);a2=pin(0,adj2,70000*w/ss);d1=h*a1/100000;xB=w-ss*a2/100000;yB=ss/8;k=tan(1,385714);yF=yB+d1;xF=xB+d1*k;xE=xF+yB*k;yE=yF+yB|| M 0 h Q w/6 h/3 xB yB L xB-yB*k 0 L w yE/2-h/20 L xE yE L xF yF Q w/4 yF+h/12 0 h Z
        cube|adj=25000|y1=ss*pin(0,adj,100000)/100000;y4=h-y1;x4=w-y1|0 y1 x4 h| nostroke M 0 y1 L x4 y1 L x4 h L 0 h Z | nostroke dark M x4 y1 L w 0 L w y4 L x4 h Z | nostroke light M 0 y1 L y1 0 L w 0 L x4 y1 Z | nofill M 0 y1 L y1 0 L w 0 L w y4 L x4 h L 0 h Z M 0 y1 L x4 y1 L w 0 M x4 y1 L x4 h
        can|adj=25000|a=pin(0,adj,50000*h/ss);y1=ss*a/200000;y3=h-y1|0 y1*2 w y3| nostroke M 0 y1 A w/2 y1 180d -180d L w y3 A w/2 y1 0 180d Z | nostroke lighter M 0 y1 A w/2 y1 180d 360d Z | nofill M w y1 A w/2 y1 0 180d A w/2 y1 180d 180d L w y3 A w/2 y1 0 180d L 0 y1
        lightningBolt|||w*8757/21600 h*7437/21600 w*13917/21600 h*14277/21600| size:21600,21600 M 8472 0 L 12860 6080 L 11050 6797 L 16577 12007 L 14767 12877 L 21600 21600 L 10012 14915 L 12222 13987 L 5022 9705 L 7602 8382 L 0 3890 Z
        heart|||w/6 h/4 w*5/6 h*2/3| M hc h/4 C hc+w*10/48 0-h/3 hc+w*49/48 h/4 hc h C hc-w*49/48 h/4 hc-w*10/48 0-h/3 hc h/4 Z
        sun|adj=25000|a=pin(12500,adj,46875);g0=50000-a;g1=g0*30274/32768;g2=g0*12540/32768;g5=50000-g1;g6=50000-g2;g7=g0*23170/32768;p=g5*.75/100000;q=g6*.75/100000;p2=p+.03662;q2=q+.03662;q3=q+.125;o1=18436/21600;o2=3163/21600;i=(50000-g7)/100000;R=g0/100000|w*i h*i w-w*i h-h*i| M w vc L w-w*p h-h*q3 L w-w*p h*q3 Z M w*o1 h*o2 L w-w*p2 h*q2 L w-w*q2 h*p2 Z M hc 0 L w-w*q3 h*p L w*q3 h*p Z M w*o2 h*o2 L w*q2 h*p2 L w*p2 h*q2 Z M 0 vc L w*p h*q3 L w*p h-h*q3 Z M w*o2 h*o1 L w*p2 h-h*q2 L w*q2 h-h*p2 Z M hc h L w*q3 h-h*p L w-w*q3 h-h*p Z M w*o1 h*o1 L w-w*q2 h-h*p2 L w-w*p2 h-h*q2 Z M w*a/100000 vc A w*R h*R 180d 360d Z
        moon|adj=50000|a=pin(0,adj,87500);d=1-a/100000;R=(1+d*d)/(2*d);g=at2((R-d)*w,h/2);x=w*a/100000;i=x*.29291;k=sqrt(1-(1-i/w)*(1-i/w))*h/2|i vc-k x vc+k| M w h A w h/2 90d 180d A R*w R*h/2 180d+g 0-2*g Z
        smileyFace|adj=4653|a=pin(-4653,adj,4653);y3=h*16515/21600;d=h*a/100000;y2=y3-d;y5=y3+d*3;wr=w*1125/21600;hr=h*1125/21600;y1=h*7570/21600;ix=cos(w/2,45d);iy=sin(h/2,45d)|hc-ix vc-iy hc+ix vc+iy| nostroke M 0 vc A w/2 h/2 180d 360d Z | dark M w*6215/21600 y1 A wr hr 180d 360d Z M w*13135/21600 y1 A wr hr 180d 360d Z | nofill M w*4969/21600 y2 Q hc y5 w*16640/21600 y2 | nofill M 0 vc A w/2 h/2 180d 360d Z
        irregularSeal1|||w*4627/21600 h*6320/21600 w*16702/21600 h*13937/21600| size:21600,21600 M 10800 5800 L 14522 0 L 14155 5325 L 18380 4457 L 16702 7315 L 21097 8137 L 17607 10475 L 21600 13290 L 16837 12942 L 18145 18095 L 14020 14457 L 13247 19737 L 10532 14935 L 8485 21600 L 7715 15627 L 4762 17617 L 5667 13937 L 135 14587 L 3722 11775 L 0 8615 L 4627 7617 L 370 2295 L 7312 6320 L 8352 2295 Z
        irregularSeal2|||w*5372/21600 h*6382/21600 w*14640/21600 h*15935/21600| size:21600,21600 M 11462 4342 L 14790 0 L 14525 5777 L 18007 3172 L 16380 6532 L 21600 6645 L 16985 9402 L 18270 11290 L 16380 12310 L 18877 15632 L 14640 14350 L 14942 17370 L 12180 15935 L 11612 18842 L 9872 17370 L 8700 19712 L 7527 18125 L 4917 21600 L 4805 18240 L 1285 17825 L 3330 15370 L 0 12877 L 3935 11592 L 1172 8270 L 5372 7817 L 4502 3625 L 8550 6382 L 9722 1887 Z
        foldedCorner|adj=16667|d=ss*pin(0,adj,50000)/100000;x1=w-d;y2=h-d;x2=x1+d/5;y1=y2+d/5|0 0 w y2| nostroke M 0 0 L w 0 L w y2 L x1 h L 0 h Z | nostroke dark M x1 h L x2 y1 L w y2 Z | nofill M x1 h L x2 y1 L w y2 L x1 h L 0 h L 0 0 L w 0 L w y2
        bevel|adj=12500|x1=ss*pin(0,adj,50000)/100000;x2=w-x1;y2=h-x1|x1 x1 x2 y2| nostroke M x1 x1 L x2 x1 L x2 y2 L x1 y2 Z | nostroke light M 0 0 L w 0 L x2 x1 L x1 x1 Z | nostroke dark M 0 h L x1 y2 L x2 y2 L w h Z | nostroke lighter M 0 0 L x1 x1 L x1 y2 L 0 h Z | nostroke darker M w 0 L w h L x2 y2 L x2 x1 Z | nofill M 0 0 L w 0 L w h L 0 h Z M x1 x1 L x2 x1 L x2 y2 L x1 y2 Z M 0 0 L x1 x1 M 0 h L x1 y2 M w 0 L x2 x1 M w h L x2 y2
        frame|adj1=12500|x1=ss*pin(0,adj1,50000)/100000;x4=w-x1;y4=h-x1|x1 x1 x4 y4| M 0 0 L w 0 L w h L 0 h Z M x1 x1 L x1 y4 L x4 y4 L x4 x1 Z
        halfFrame|adj1=33333 adj2=33333|a2=pin(0,adj2,100000*w/ss);x1=ss*a2/100000;a1=pin(0,adj1,100000*(h-h*x1/w)/ss);y1=ss*a1/100000;x2=w-y1*w/h;y2=h-x1*h/w|0 0 (x2+w)/2 (y2+h)/2| M 0 0 L w 0 L x2 y1 L x1 y1 L x1 y2 L 0 h Z
        corner|adj1=50000 adj2=50000|x1=ss*pin(0,adj2,100000*w/ss)/100000;y1=h-ss*pin(0,adj1,100000*h/ss)/100000;d=w-h|0 if(d,y1,0) if(d,w,x1) h| M 0 0 L x1 0 L x1 y1 L w y1 L w h L 0 h Z
        diagStripe|adj=50000|a=pin(0,adj,100000);x2=w*a/100000;y2=h*a/100000|0 0 (x2+w)/2 (y2+h)/2| M 0 y2 L x2 0 L w 0 L 0 h Z
        plus|adj=25000|x1=ss*pin(0,adj,50000)/100000;x2=w-x1;y2=h-x1;d=w-h|if(d,0,x1) if(d,x1,0) if(d,w,x2) if(d,y2,h)| M 0 x1 L x1 x1 L x1 0 L x2 0 L x2 x1 L w x1 L w y2 L x2 y2 L x2 h L x1 h L x1 y2 L 0 y2 Z
        leftBracket|adj=8333|y1=ss*pin(0,adj,50000*h/ss)/100000;y2=h-y1;i=y1*.29289|w*.29289 i w h-i| nostroke M w h A w y1 90d 90d L 0 y1 A w y1 180d 90d Z | nofill M w h A w y1 90d 90d L 0 y1 A w y1 180d 90d
        rightBracket|=leftBracket flipx
        leftBrace|adj1=8333 adj2=50000|a2=pin(0,adj2,100000);a1=pin(0,adj1,min(100000-a2,a2)/2*h/ss);y1=ss*a1/100000;y3=h*a2/100000;i=y1*.29289|hc+w/2*.29289 i w h-i| nostroke M w h A w/2 y1 90d 90d L hc y3+y1 A w/2 y1 0 -90d A w/2 y1 90d -90d L hc y1 A w/2 y1 180d 90d Z | nofill M w h A w/2 y1 90d 90d L hc y3+y1 A w/2 y1 0 -90d A w/2 y1 90d -90d L hc y1 A w/2 y1 180d 90d
        rightBrace|=leftBrace flipx
        bracketPair|adj=16667|x1=ss*pin(0,adj,50000)/100000;x2=w-x1;y2=h-x1;i=x1*.29289|i i w-i h-i| nostroke M 0 x1 A x1 x1 180d 90d L x2 0 A x1 x1 270d 90d L w y2 A x1 x1 0 90d L x1 h A x1 x1 90d 90d Z | nofill M x1 h A x1 x1 90d 90d L 0 x1 A x1 x1 180d 90d M x2 0 A x1 x1 270d 90d L w y2 A x1 x1 0 90d
        bracePair|adj=8333|x1=ss*pin(0,adj,25000)/100000;x2=x1*2;x3=w-x2;x4=w-x1;y2=vc-x1;y3=vc+x1;y4=h-x1;i=x1*1.29289|i x1*.29289 w-i h-x1*.29289| nostroke M x2 h A x1 x1 90d 90d L x1 y3 A x1 x1 0 -90d A x1 x1 90d -90d L x1 x1 A x1 x1 180d 90d L x3 0 A x1 x1 270d 90d L x4 y2 A x1 x1 180d -90d A x1 x1 270d -90d L x4 y4 A x1 x1 0 90d Z | nofill M x2 h A x1 x1 90d 90d L x1 y3 A x1 x1 0 -90d A x1 x1 90d -90d L x1 x1 A x1 x1 180d 90d M x3 0 A x1 x1 270d 90d L x4 y2 A x1 x1 180d -90d A x1 x1 270d -90d L x4 y4 A x1 x1 0 90d
        bentConnector2|||| nofill M 0 0 L w 0 L w h
        bentConnector3|adj1=50000|x1=w*adj1/100000|| nofill M 0 0 L x1 0 L x1 h L w h
        bentConnector4|adj1=50000 adj2=50000|x1=w*adj1/100000;y2=h*adj2/100000|| nofill M 0 0 L x1 0 L x1 y2 L w y2 L w h
        bentConnector5|adj1=50000 adj2=50000 adj3=50000|x1=w*adj1/100000;y2=h*adj2/100000;x3=w*adj3/100000|| nofill M 0 0 L x1 0 L x1 y2 L x3 y2 L x3 h L w h
        curvedConnector2|||| nofill M 0 0 C w/2 0 w h/2 w h
        curvedConnector3|adj1=50000|x2=w*adj1/100000|| nofill M 0 0 C x2/2 0 x2 h/4 x2 vc C x2 h*3/4 (w+x2)/2 h w h
        curvedConnector4|adj1=50000 adj2=50000|x2=w*adj1/100000;x3=(w+x2)/2;y4=h*adj2/100000;y1=y4/2|| nofill M 0 0 C x2/2 0 x2 y1/2 x2 y1 C x2 (y1+y4)/2 (x2+x3)/2 y4 x3 y4 C (x3+w)/2 y4 w (h+y4)/2 w h
        curvedConnector5|adj1=50000 adj2=50000 adj3=50000|x3=w*adj1/100000;x6=w*adj3/100000;x1=(x3+x6)/2;y4=h*adj2/100000;y1=y4/2;y5=(h+y4)/2|| nofill M 0 0 C x3/2 0 x3 y1/2 x3 y1 C x3 (y1+y4)/2 (x3+x1)/2 y4 x1 y4 C (x6+x1)/2 y4 x6 (y5+y4)/2 x6 y5 C x6 (y5+h)/2 (x6+w)/2 h w h
        borderCallout1|adj1=18750 adj2=-8333 adj3=112500 adj4=-38333|k=100000|| M 0 0 L w 0 L w h L 0 h Z | nofill M w*adj2/k h*adj1/k L w*adj4/k h*adj3/k
        borderCallout2|adj1=18750 adj2=-8333 adj3=18750 adj4=-16667 adj5=112500 adj6=-46667|k=100000|| M 0 0 L w 0 L w h L 0 h Z | nofill M w*adj2/k h*adj1/k L w*adj4/k h*adj3/k L w*adj6/k h*adj5/k
        borderCallout3|adj1=18750 adj2=-8333 adj3=18750 adj4=-16667 adj5=100000 adj6=-16667 adj7=112963 adj8=-8333|k=100000|| M 0 0 L w 0 L w h L 0 h Z | nofill M w*adj2/k h*adj1/k L w*adj4/k h*adj3/k L w*adj6/k h*adj5/k L w*adj8/k h*adj7/k
        callout1|adj1=18750 adj2=-8333 adj3=112500 adj4=-38333|k=100000|| nostroke M 0 0 L w 0 L w h L 0 h Z | nofill M w*adj2/k h*adj1/k L w*adj4/k h*adj3/k
        callout2|adj1=18750 adj2=-8333 adj3=18750 adj4=-16667 adj5=112500 adj6=-46667|k=100000|| nostroke M 0 0 L w 0 L w h L 0 h Z | nofill M w*adj2/k h*adj1/k L w*adj4/k h*adj3/k L w*adj6/k h*adj5/k
        callout3|adj1=18750 adj2=-8333 adj3=18750 adj4=-16667 adj5=100000 adj6=-16667 adj7=112963 adj8=-8333|k=100000|| nostroke M 0 0 L w 0 L w h L 0 h Z | nofill M w*adj2/k h*adj1/k L w*adj4/k h*adj3/k L w*adj6/k h*adj5/k L w*adj8/k h*adj7/k
        accentCallout1|adj1=18750 adj2=-8333 adj3=112500 adj4=-38333|k=100000;x1=w*adj2/k|| nostroke M 0 0 L w 0 L w h L 0 h Z | nofill M x1 0 L x1 h M x1 h*adj1/k L w*adj4/k h*adj3/k
        accentCallout2|adj1=18750 adj2=-8333 adj3=18750 adj4=-16667 adj5=112500 adj6=-46667|k=100000;x1=w*adj2/k|| nostroke M 0 0 L w 0 L w h L 0 h Z | nofill M x1 0 L x1 h M x1 h*adj1/k L w*adj4/k h*adj3/k L w*adj6/k h*adj5/k
        accentCallout3|adj1=18750 adj2=-8333 adj3=18750 adj4=-16667 adj5=100000 adj6=-16667 adj7=112963 adj8=-8333|k=100000;x1=w*adj2/k|| nostroke M 0 0 L w 0 L w h L 0 h Z | nofill M x1 0 L x1 h M x1 h*adj1/k L w*adj4/k h*adj3/k L w*adj6/k h*adj5/k L w*adj8/k h*adj7/k
        accentBorderCallout1|adj1=18750 adj2=-8333 adj3=112500 adj4=-38333|k=100000;x1=w*adj2/k|| M 0 0 L w 0 L w h L 0 h Z | nofill M x1 0 L x1 h M x1 h*adj1/k L w*adj4/k h*adj3/k
        accentBorderCallout2|adj1=18750 adj2=-8333 adj3=18750 adj4=-16667 adj5=112500 adj6=-46667|k=100000;x1=w*adj2/k|| M 0 0 L w 0 L w h L 0 h Z | nofill M x1 0 L x1 h M x1 h*adj1/k L w*adj4/k h*adj3/k L w*adj6/k h*adj5/k
        accentBorderCallout3|adj1=18750 adj2=-8333 adj3=18750 adj4=-16667 adj5=100000 adj6=-16667 adj7=112963 adj8=-8333|k=100000;x1=w*adj2/k|| M 0 0 L w 0 L w h L 0 h Z | nofill M x1 0 L x1 h M x1 h*adj1/k L w*adj4/k h*adj3/k L w*adj6/k h*adj5/k L w*adj8/k h*adj7/k
        wedgeRectCallout|adj1=-20833 adj2=62500|dx=w*adj1/100000;dy=h*adj2/100000;xp=hc+dx;yp=vc+dy;dz=abs(dy)-abs(dx*h/w);x1=w*if(dx,7,2)/12;x2=w*if(dx,10,5)/12;y1=h*if(dy,7,2)/12;y2=h*if(dy,10,5)/12;xl=if(dz,0,if(dx,0,xp));xt=if(dz,if(dy,x1,xp),x1);xr=if(dz,w,if(dx,xp,w));xb=if(dz,if(dy,xp,x1),x1);yl=if(dz,y1,if(dx,y1,yp));yt=if(dz,if(dy,0,yp),0);yr=if(dz,y1,if(dx,yp,y1));yb=if(dz,if(dy,yp,h),h)|0 0 w h| M 0 0 L x1 0 L xt yt L x2 0 L w 0 L w y1 L xr yr L w y2 L w h L x2 h L xb yb L x1 h L 0 h L 0 y2 L xl yl L 0 y1 Z
        wedgeRoundRectCallout|adj1=-20833 adj2=62500 adj3=16667|dx=w*adj1/100000;dy=h*adj2/100000;xp=hc+dx;yp=vc+dy;dz=abs(dy)-abs(dx*h/w);x1=w*if(dx,7,2)/12;x2=w*if(dx,10,5)/12;y1=h*if(dy,7,2)/12;y2=h*if(dy,10,5)/12;xl=if(dz,0,if(dx,0,xp));xt=if(dz,if(dy,x1,xp),x1);xr=if(dz,w,if(dx,xp,w));xb=if(dz,if(dy,xp,x1),x1);yl=if(dz,y1,if(dx,y1,yp));yt=if(dz,if(dy,0,yp),0);yr=if(dz,y1,if(dx,yp,y1));yb=if(dz,if(dy,yp,h),h);u=ss*adj3/100000;i=u*.29289|i i w-i h-i| M 0 u A u u 180d 90d L x1 0 L xt yt L x2 0 L w-u 0 A u u 270d 90d L w y1 L xr yr L w y2 L w h-u A u u 0 90d L x2 h L xb yb L x1 h L u h A u u 90d 90d L 0 y2 L xl yl L 0 y1 Z
        wedgeEllipseCallout|adj1=-20833 adj2=62500|dx=w*adj1/100000;dy=h*adj2/100000;g=at2(dx*h,dy*w);x1=cos(w/2,g+11d);y1=sin(h/2,g+11d);x2=cos(w/2,g-11d);y2=sin(h/2,g-11d);s=at2(x1,y1);q=at2(x2,y2)-s;sw=if(q,q,q+360d);ix=cos(w/2,45d);iy=sin(h/2,45d)|hc-ix vc-iy hc+ix vc+iy| M hc+dx vc+dy L hc+x1 vc+y1 A w/2 h/2 s sw Z
        cloud|||w*2977/21600 h*3262/21600 w*17087/21600 h*17337/21600| size:43200,43200 M 3900 14370 A 6753 9190 -11429249 7426832 A 5333 7267 -8646143 5396714 A 4365 5945 -8748475 5983381 A 4857 6595 -7859164 7034504 A 5333 7273 -4722533 6541615 A 6775 9220 -2776035 7816140 A 5785 7867 37501 6842000 A 6752 9215 1347096 6910353 A 7720 10543 3974558 4542661 A 4360 5918 -16496525 8804134 A 4345 5945 -14809710 9151131 Z | nofill size:43200,43200 M 4693 26177 A 4345 5945 5204520 1585770 M 6928 34899 A 4360 5918 4416628 686848 M 16478 39090 A 6752 9215 8257449 844866 M 28827 34751 A 6752 9215 387196 959901 M 34129 22954 A 5785 7867 -4217541 4255042 M 41798 15354 A 5333 7273 1819082 1665090 M 38324 5426 A 4857 6595 -824660 891534 M 29078 3952 A 4857 6595 -8950887 1091722 M 22141 4720 A 4365 5945 -9809656 1061181 M 14000 5192 A 6753 9190 -4002417 739161 M 4127 15789 A 6753 9190 9459261 711490
        cloudCallout|adj1=-20833 adj2=62500|dx=w*adj1/100000;dy=h*adj2/100000;g=at2(dx*h,dy*w);ex=cos(w/2,g);ey=sin(h/2,g);r1=ss*1800/21600;r2=r1*2/3;r3=r1/3|w*2977/21600 h*3262/21600 w*17087/21600 h*17337/21600| size:43200,43200 M 3900 14370 A 6753 9190 -11429249 7426832 A 5333 7267 -8646143 5396714 A 4365 5945 -8748475 5983381 A 4857 6595 -7859164 7034504 A 5333 7273 -4722533 6541615 A 6775 9220 -2776035 7816140 A 5785 7867 37501 6842000 A 6752 9215 1347096 6910353 A 7720 10543 3974558 4542661 A 4360 5918 -16496525 8804134 A 4345 5945 -14809710 9151131 Z | M hc+ex+(dx-ex)*.3-r1 vc+ey+(dy-ey)*.3 A r1 r1 180d 360d Z M hc+ex+(dx-ex)*.72-r2 vc+ey+(dy-ey)*.72 A r2 r2 180d 360d Z M hc+dx-r3 vc+dy A r3 r3 180d 360d Z | nofill size:43200,43200 M 4693 26177 A 4345 5945 5204520 1585770 M 6928 34899 A 4360 5918 4416628 686848 M 16478 39090 A 6752 9215 8257449 844866 M 28827 34751 A 6752 9215 387196 959901 M 34129 22954 A 5785 7867 -4217541 4255042 M 41798 15354 A 5333 7273 1819082 1665090 M 38324 5426 A 4857 6595 -824660 891534 M 29078 3952 A 4857 6595 -8950887 1091722 M 22141 4720 A 4365 5945 -9809656 1061181 M 14000 5192 A 6753 9190 -4002417 739161 M 4127 15789 A 6753 9190 9459261 711490
        ribbon|adj1=16667 adj2=50000|a1=pin(0,adj1,33333);a2=pin(25000,adj2,75000);e=w/8;c=w/32;x2=hc-w*a2/200000;x9=w-x2;x3=x2+c;x8=x9-c;x5=x2+e;x6=x9-e;x4=x5-c;x7=x6+c;y1=h*a1/200000;y2=y1*2;y4=h-y2;y3=y4/2;hR=y1/2;y5=h-hR;y6=y2-hR|x2 y2 x9 h| nostroke M 0 0 L x4 0 A c hR 270d 180d L x3 y1 A c hR 270d -180d L x8 y2 A c hR 90d -180d L x7 y1 A c hR 90d 180d L w 0 L w-e y3 L w y4 L x9 y4 L x9 y5 A c hR 0 90d L x3 h A c hR 90d 90d L x2 y4 L 0 y4 L e y3 Z | nostroke dark M x5 hR A c hR 0 90d L x3 y1 A c hR 270d -180d L x5 y2 Z M x6 hR A c hR 180d -90d L x8 y1 A c hR 270d 180d L x6 y2 Z | nofill M 0 0 L x4 0 A c hR 270d 180d L x3 y1 A c hR 270d -180d L x8 y2 A c hR 90d -180d L x7 y1 A c hR 90d 180d L w 0 L w-e y3 L w y4 L x9 y4 L x9 y5 A c hR 0 90d L x3 h A c hR 90d 90d L x2 y4 L 0 y4 L e y3 Z M x5 hR L x5 y2 M x6 y2 L x6 hR M x2 y4 L x2 y6 M x9 y6 L x9 y4
        ribbon2|=ribbon flipy
        ellipseRibbon|adj1=25000 adj2=50000 adj3=12500|a1=pin(0,adj1,100000);a2=pin(25000,adj2,75000);a3=pin(max(0,a1-(100000-a1)/2),adj3,a1);e=w/8;x2=hc-w*a2/200000;x3=x2+e;x4=w-x3;x5=w-x2;d1=h*a3/100000;f=4*d1/w;y1=f*(x3-x3*x3/w);c1=x3/2;k1=f*c1;p=h*a1/100000;d3=p-d1;q5=f*(x2-x2*x2/w);y3=q5+d3;k3=d1+d3-y3+d1+d3;rh=h-p;y2=(d1*14/16+rh)/2;y5=q5+rh;y6=y3+rh;c4=x2/2;k4=f*c4+rh;y7=y1+d3;k7=p+p-y7|x2 p x5 y6| nostroke M 0 0 Q c1 k1 x3 y1 L x2 y3 Q hc k3 x5 y3 L x4 y1 Q w-c1 k1 w 0 L w-e y2 L w rh Q w-c4 k4 x5 y5 L x5 y6 Q hc k3+rh x2 y6 L x2 y5 Q c4 k4 0 rh L e y2 Z | nostroke dark M x3 y7 L x3 y1 L x2 y3 Q hc k3 x5 y3 L x4 y1 L x4 y7 Q hc k7 x3 y7 Z | nofill M 0 0 Q c1 k1 x3 y1 L x2 y3 Q hc k3 x5 y3 L x4 y1 Q w-c1 k1 w 0 L w-e y2 L w rh Q w-c4 k4 x5 y5 L x5 y6 Q hc k3+rh x2 y6 L x2 y5 Q c4 k4 0 rh L e y2 Z M x2 y5 L x2 y3 M x5 y3 L x5 y5 M x3 y1 L x3 y7 M x4 y7 L x4 y1
        ellipseRibbon2|=ellipseRibbon flipy
        leftRightRibbon|adj1=50000 adj2=50000 adj3=16667|a3=pin(0,adj3,33333);a1=pin(0,adj1,100000-a3);c=w/32;a2=pin(0,adj2,100000*(w/2-c)/ss);x1=ss*a2/100000;x4=w-x1;d1=h*a1/200000;d2=0-h*a3/200000;l1=vc+d2-d1;r4=vc+d1-d2;l2=l1+d1;r3=h-l2;l4=l2*2;r1=h-l4;l3=l4-l1;r2=h-l3;hR=a3*ss/400000;x2=hc-c;x3=hc+c|x1 l1 x4 r4| nostroke M 0 l2 L x1 0 L x1 l1 L hc l1 A c hR 270d 180d A c hR 270d -180d L x4 r2 L x4 r1 L w r3 L x4 h L x4 r4 L hc r4 A c hR 90d 90d L x2 l3 L x1 l3 L x1 l4 Z | nostroke dark M x3 l1+hR A c hR 0 90d A c hR 270d -180d L x3 r2 Z | nofill M 0 l2 L x1 0 L x1 l1 L hc l1 A c hR 270d 180d A c hR 270d -180d L x4 r2 L x4 r1 L w r3 L x4 h L x4 r4 L hc r4 A c hR 90d 90d L x2 l3 L x1 l3 L x1 l4 Z M x3 l1+hR L x3 r2 M x2 r2-hR L x2 l3
        verticalScroll|adj=12500|c=ss*pin(0,adj,25000)/100000;e=c/2;f=c/4;x6=w-c;x7=w-e;y3=h-c;y4=h-e;x3=c+e;x4=c+c|c c x6 y4| nostroke M e h A e e 90d 270d L e y4 A f f 90d -180d L c y3 L c e A e e 180d 90d L x7 0 A e e 270d 180d L x6 c L x6 y4 A e e 0 90d Z | nostroke dark M x4 e A e e 0 90d A f f 90d 180d Z M c y4 A e e 0 270d A f f 270d 180d Z | nofill M c y3 L c e A e e 180d 90d L x7 0 A e e 270d 180d L x6 c L x6 y4 A e e 0 90d L e h A e e 90d 180d Z M x3 0 A e e 270d 180d A f f 90d 180d L x4 e M x6 c L x3 c M e y3 A f f 270d 180d L c y4 M e h A e e 90d -90d L c y3
        horizontalScroll|=verticalScroll turned
        wave|adj1=12500 adj2=0|a1=pin(0,adj1,20000);a2=pin(-10000,adj2,10000);y1=h*a1/100000;d=y1*10/3;y4=h-y1;o=w*a2/50000;d2=if(o,0,o);d5=if(o,o,0);x2=0-d2;x5=w-d5;k=(d2+x5)/3;x3=x2+k;x4=(x3+x5)/2;x6=d5;x10=w+d2;x7=x6+k;x8=(x7+x10)/2|max(x2,x6) y1*2 min(x5,x10) h-y1*2| M x2 y1 C x3 y1-d x4 y1+d x5 y1 L x10 y4 C x8 y4+d x7 y4-d x6 y4 Z
        doubleWave|adj1=6250 adj2=0|a1=pin(0,adj1,12500);a2=pin(-10000,adj2,10000);y1=h*a1/100000;d=y1*10/3;y4=h-y1;o=w*a2/50000;d2=if(o,0,o);d5=if(o,o,0);p=0-d2;q=w-d5;k=(q-p)/6;s=d5|max(p,s) y1*2 min(q,s+6*k) h-y1*2| M p y1 C p+k y1-d p+2*k y1+d p+3*k y1 C p+4*k y1-d p+5*k y1+d q y1 L s+6*k y4 C s+5*k y4+d s+4*k y4-d s+3*k y4 C s+2*k y4+d s+k y4-d s y4 Z
        flowChartProcess|||| M 0 0 L w 0 L w h L 0 h Z
        flowChartAlternateProcess||x1=ss/6;x2=w-x1;y2=h-x1;i=x1*.29289|i i w-i h-i| M 0 x1 A x1 x1 180d 90d L x2 0 A x1 x1 270d 90d L w y2 A x1 x1 0 90d L x1 h A x1 x1 90d 90d Z
        flowChartDecision|||w/4 h/4 w*3/4 h*3/4| M 0 h/2 L w/2 0 L w h/2 L w/2 h Z
        flowChartInputOutput|||w/5 0 w*4/5 h| M 0 h L w/5 0 L w 0 L w*4/5 h Z
        flowChartPredefinedProcess|||w/8 0 w*7/8 h| nostroke M 0 0 L w 0 L w h L 0 h Z | nofill M w/8 0 L w/8 h M w*7/8 0 L w*7/8 h | nofill M 0 0 L w 0 L w h L 0 h Z
        flowChartInternalStorage|||w/8 h/8 w h| nostroke M 0 0 L w 0 L w h L 0 h Z | nofill M w/8 0 L w/8 h M 0 h/8 L w h/8 | nofill M 0 0 L w 0 L w h L 0 h Z
        flowChartDocument|||0 0 w h*17322/21600| size:21600,21600 M 0 0 L 21600 0 L 21600 17322 C 10800 17322 10800 23922 0 20172 Z
        flowChartMultidocument|||0 h*3675/21600 w*18595/21600 h*18022/21600| size:21600,21600 M 2972 1815 L 2972 0 L 21600 0 L 21600 14392 C 20800 14392 20000 14467 20000 14467 L 20000 1815 Z | size:21600,21600 M 1532 3675 L 1532 1815 L 20000 1815 L 20000 16252 C 19298 16252 18595 16352 18595 16352 L 18595 3675 Z | size:21600,21600 M 0 20782 C 9298 23542 9298 18022 18595 18022 L 18595 3675 L 0 3675 Z
        flowChartTerminator|||w*1018/21600 h*3163/21600 w*20582/21600 h*18437/21600| size:21600,21600 M 3475 0 L 18125 0 A 3475 10800 270d 180d L 3475 21600 A 3475 10800 90d 180d Z
        flowChartPreparation|||w/5 0 w*4/5 h| M 0 vc L w/5 0 L w*4/5 0 L w vc L w*4/5 h L w/5 h Z
        flowChartManualInput|||0 h/5 w h| M 0 h/5 L w 0 L w h L 0 h Z
        flowChartManualOperation|||w/5 0 w*4/5 h| M 0 0 L w 0 L w*4/5 h L w/5 h Z
        flowChartConnector||ix=cos(w/2,45d);iy=sin(h/2,45d)|hc-ix vc-iy hc+ix vc+iy| M 0 vc A w/2 h/2 180d 360d Z
        flowChartPunchedCard|||0 h/5 w h| M 0 h/5 L w/5 0 L w 0 L w h L 0 h Z
        flowChartPunchedTape|||0 h/5 w h*4/5| size:20,20 M 0 2 A 5 2 180d -180d A 5 2 180d 180d L 20 18 A 5 2 0 -180d A 5 2 0 180d Z
        flowChartSummingJunction||ix=cos(w/2,45d);iy=sin(h/2,45d)|hc-ix vc-iy hc+ix vc+iy| nostroke M 0 vc A w/2 h/2 180d 360d Z | nofill M hc-ix vc-iy L hc+ix vc+iy M hc+ix vc-iy L hc-ix vc+iy | nofill M 0 vc A w/2 h/2 180d 360d Z
        flowChartOr||ix=cos(w/2,45d);iy=sin(h/2,45d)|hc-ix vc-iy hc+ix vc+iy| nostroke M 0 vc A w/2 h/2 180d 360d Z | nofill M hc 0 L hc h M 0 vc L w vc | nofill M 0 vc A w/2 h/2 180d 360d Z
        flowChartCollate|||w/4 h/4 w*3/4 h*3/4| M 0 0 L w 0 L hc vc L w h L 0 h L hc vc Z
        flowChartSort|||w/4 h/4 w*3/4 h*3/4| nostroke M 0 vc L hc 0 L w vc L hc h Z | nofill M 0 vc L w vc | nofill M 0 vc L hc 0 L w vc L hc h Z
        flowChartExtract|||w/4 h/2 w*3/4 h| M 0 h L hc 0 L w h Z
        flowChartMerge|||w/4 0 w*3/4 h/2| M 0 0 L w 0 L hc h Z
        flowChartOfflineStorage|||w/4 0 w*3/4 h/2| nostroke M 0 0 L w 0 L hc h Z | nofill M w*2/5 h*4/5 L w*3/5 h*4/5 | nofill M 0 0 L w 0 L hc h Z
        flowChartOnlineStorage|||w/6 0 w*5/6 h| M w/6 0 L w 0 A w/6 h/2 270d -180d L w/6 h A w/6 h/2 90d 180d Z
        flowChartMagneticTape||ix=cos(w/2,45d);iy=sin(h/2,45d);g=at2(w,h)|hc-ix vc-iy hc+ix vc+iy| M hc h A w/2 h/2 90d 270d A w/2 h/2 0 g L w vc+iy L w h Z
        flowChartMagneticDisk|||0 h/3 w h*5/6| nostroke M 0 h/6 A w/2 h/6 180d 180d L w h*5/6 A w/2 h/6 0 180d Z | nofill M w h/6 A w/2 h/6 0 180d | nofill M 0 h/6 A w/2 h/6 180d 180d L w h*5/6 A w/2 h/6 0 180d Z
        flowChartMagneticDrum|||w/6 0 w*2/3 h| nostroke M w/6 0 L w*5/6 0 A w/6 h/2 270d 180d L w/6 h A w/6 h/2 90d 180d Z | nofill M w*5/6 h A w/6 h/2 90d 180d | nofill M w/6 0 L w*5/6 0 A w/6 h/2 270d 180d L w/6 h A w/6 h/2 90d 180d Z
        flowChartDisplay|||w/6 0 w*5/6 h| M 0 vc L w/6 0 L w*5/6 0 A w/6 h/2 270d 180d L w/6 h Z
        flowChartDelay||ix=cos(w/2,45d);iy=sin(h/2,45d)|0 vc-iy hc+ix vc+iy| M 0 0 L hc 0 A w/2 h/2 270d 180d L 0 h Z
        flowChartOffpageConnector|||0 0 w h*4/5| M 0 0 L w 0 L w h*4/5 L hc h L 0 h*4/5 Z
        actionButtonBlank|||| M 0 0 L w 0 L w h L 0 h Z
        actionButtonBackPrevious||d=ss*3/8|| M 0 0 L w 0 L w h L 0 h Z | darker M hc-d vc L hc+d vc-d L hc+d vc+d Z
        actionButtonForwardNext||d=ss*3/8|| M 0 0 L w 0 L w h L 0 h Z | darker M hc+d vc L hc-d vc-d L hc-d vc+d Z
        actionButtonBeginning||d=ss*3/8;c=d/4|| M 0 0 L w 0 L w h L 0 h Z | darker M hc-d+c*2 vc L hc+d vc-d L hc+d vc+d Z M hc-d vc-d L hc-d+c vc-d L hc-d+c vc+d L hc-d vc+d Z
        actionButtonEnd||d=ss*3/8;c=d/4|| M 0 0 L w 0 L w h L 0 h Z | darker M hc+d-c*2 vc L hc-d vc-d L hc-d vc+d Z M hc+d vc-d L hc+d-c vc-d L hc+d-c vc+d L hc+d vc+d Z
        actionButtonHome||d=ss*3/8;c=d/8|| M 0 0 L w 0 L w h L 0 h Z | darker M hc vc-d L hc-d vc L hc-d+c*2 vc L hc-d+c*2 vc+d L hc+d-c*2 vc+d L hc+d-c*2 vc L hc+d vc L hc+d-c*2 vc-c*2 L hc+d-c*2 vc-d+c L hc+d-c*4 vc-d+c L hc+d-c*4 vc-c*4 Z | lighter M hc-c vc+c*3 L hc+c vc+c*3 L hc+c vc+d L hc-c vc+d Z
        actionButtonInformation||d=ss*3/8;c=d/8|| M 0 0 L w 0 L w h L 0 h Z | darker M hc-d vc A d d 180d 360d Z | lighter M hc-c vc-c*5 A c c 180d 360d Z M hc-c*2 vc-c*3 L hc+c vc-c*3 L hc+c vc+c*4 L hc+c*2 vc+c*4 L hc+c*2 vc+c*5 L hc-c*2 vc+c*5 L hc-c*2 vc+c*4 L hc-c vc+c*4 L hc-c vc-c*2 L hc-c*2 vc-c*2 Z
        actionButtonHelp||d=ss*3/8;c=d/8|| M 0 0 L w 0 L w h L 0 h Z | darker M hc-c*4 vc-c*3 A c*4 c*4 180d 180d C hc+c*4 vc-c hc+c vc hc+c vc+c*3 L hc-c vc+c*3 C hc-c vc-c hc+c*2 vc-c*2 hc+c*2 vc-c*3 A c*2 c*2 0 -180d Z M hc-c*1.4 vc+c*6 A c*1.4 c*1.4 180d 360d Z
        actionButtonDocument||d=ss*3/8;c=d*3/4|| M 0 0 L w 0 L w h L 0 h Z | lighter M hc-c vc-d L hc+c-d/2 vc-d L hc+c vc-d/2 L hc+c vc+d L hc-c vc+d Z | darker M hc+c-d/2 vc-d L hc+c vc-d/2 L hc+c-d/2 vc-d/2 Z
        actionButtonReturn||d=ss*3/8;c=d/4|| M 0 0 L w 0 L w h L 0 h Z | darker M hc+d vc-c*2 L hc+c*2 vc-d L hc vc-c*2 L hc+c vc-c*2 L hc+c vc+c A c c 0 90d L hc-c vc+c*2 A c c 90d 90d L hc-c*2 vc-c*2 L hc-d vc-c*2 L hc-d vc+c A c*3 c*3 180d -90d L hc vc+d A c*3 c*3 90d -90d L hc+c*3 vc-c*2 Z
        actionButtonSound||d=ss*3/8;c=d/8|| M 0 0 L w 0 L w h L 0 h Z | darker M hc-d vc-c*3 L hc-c*3 vc-c*3 L hc+c*2 vc-d L hc+c*2 vc+d L hc-c*3 vc+c*3 L hc-d vc+c*3 Z | nofill M hc+c*4 vc-c*3 L hc+d vc-c*5 M hc+c*4 vc L hc+d vc M hc+c*4 vc+c*3 L hc+d vc+c*5
        actionButtonMovie||d=ss*3/8;c=d/8|| M 0 0 L w 0 L w h L 0 h Z | darker M hc-d vc-c*4 L hc+c*4 vc-c*4 L hc+c*4 vc-c L hc+d vc-c*3 L hc+d vc+c*3 L hc+c*4 vc+c L hc+c*4 vc+c*4 L hc-d vc+c*4 Z
        gear6|adj1=15000 adj2=3526|c=ss*pin(0,adj1,20000)/100000;d=ss*pin(0,adj2,5358)/100000|w/2-(w/2-c)*.7 h/2-(h/2-c)*.7 w/2+(w/2-c)*.7 h/2+(h/2-c)*.7| GEAR 6 c d
        gear9|adj1=10000 adj2=1763|c=ss*pin(0,adj1,20000)/100000;d=ss*pin(0,adj2,2679)/100000|w/2-(w/2-c)*.7 h/2-(h/2-c)*.7 w/2+(w/2-c)*.7 h/2+(h/2-c)*.7| GEAR 9 c d
        funnel||d=ss/20;q=h/4;g=at2(cos(w/2,8d),sin(q,8d));s=180d-g;r3=w/8;k3=h/16;cy=h-k3|| M hc+ellx(w/2,q,s) q+elly(w/2,q,s) A w/2 q s 180d+2*g L hc+ellx(r3,k3,g) cy+elly(r3,k3,g) A r3 k3 g 180d-2*g Z M d q A w/2-d q-d 180d -360d Z
        mathPlus|adj1=23520|dx=w*.36745;dy=h*.36745;d=ss*pin(0,adj1,73490)/200000|hc-dx vc-d hc+dx vc+d| M hc-dx vc-d L hc-d vc-d L hc-d vc-dy L hc+d vc-dy L hc+d vc-d L hc+dx vc-d L hc+dx vc+d L hc+d vc+d L hc+d vc+dy L hc-d vc+dy L hc-d vc+d L hc-dx vc+d Z
        mathMinus|adj1=23520|dx=w*.36745;d=h*pin(0,adj1,100000)/200000|hc-dx vc-d hc+dx vc+d| M hc-dx vc-d L hc+dx vc-d L hc+dx vc+d L hc-dx vc+d Z
        mathMultiply|adj1=23520|th=ss*pin(0,adj1,51965)/100000;g=at2(w,h);sa=sin(1,g);ca=cos(1,g);ta=tan(1,g);dl=mod(w,h,0);lM=dl*.48035;xM=ca*lM/2;yM=sa*lM/2;xA=xM-sa*th/2;yA=yM+ca*th/2;xB=xM+sa*th/2;yB=yM-ca*th/2;yC=(hc-xB)*ta+yB;k=(vc-yA)/ta|xA yB w-xA h-yB| M xA yA L xB yB L hc yC L w-xB yB L w-xA yA L w-xA-k vc L w-xA h-yA L w-xB h-yB L hc h-yC L xB h-yB L xA h-yA L xA+k vc Z
        mathDivide|adj1=23520 adj2=5880 adj3=11760|a1=pin(1000,adj1,36745);a3=pin(1000,adj3,min((73490-a1)/4,36745*w/h));a2=pin(0,adj2,73490-4*a3-a1);d=h*a1/200000;r=h*a3/100000;dx=w*.36745;y1=vc-d-h*a2/100000-2*r|hc-dx vc-d hc+dx vc+d| M hc y1 A r r 270d 360d Z M hc h-y1 A r r 90d 360d Z M hc-dx vc-d L hc+dx vc-d L hc+dx vc+d L hc-dx vc+d Z
        mathEqual|adj1=23520 adj2=11760|a1=pin(0,adj1,36745);a2=pin(0,adj2,100000-2*a1);d1=h*a1/100000;d2=h*a2/200000;dx=w*.36745|hc-dx vc-d2-d1 hc+dx vc+d2+d1| M hc-dx vc-d2-d1 L hc+dx vc-d2-d1 L hc+dx vc-d2 L hc-dx vc-d2 Z M hc-dx vc+d2 L hc+dx vc+d2 L hc+dx vc+d2+d1 L hc-dx vc+d2+d1 Z
        mathNotEqual|adj1=23520 adj2=6600000 adj3=11760|a1=pin(0,adj1,50000);g=pin(70d,adj2,110d);a3=pin(0,adj3,100000-2*a1);d1=h*a1/100000;d2=h*a3/200000;dx=w*.36745;k=h/2/tan(1,g);t=d1/2/sin(1,g)|hc-dx vc-d2-d1 hc+dx vc+d2+d1| union M hc-dx vc-d2-d1 L hc+dx vc-d2-d1 L hc+dx vc-d2 L hc-dx vc-d2 Z M hc-dx vc+d2 L hc+dx vc+d2 L hc+dx vc+d2+d1 L hc-dx vc+d2+d1 Z M hc-k-t 0 L hc-k+t 0 L hc+k+t h L hc+k-t h Z
        cornerTabs||d=mod(w,h,0)/20|| M 0 0 L d 0 L 0 d Z M 0 h-d L d h L 0 h Z M w-d 0 L w 0 L w d Z M w h-d L w h L w-d h Z
        squareTabs||d=mod(w,h,0)/20|| M 0 0 L d 0 L d d L 0 d Z M 0 h-d L d h-d L d h L 0 h Z M w-d 0 L w 0 L w d L w-d d Z M w-d h-d L w h-d L w h L w-d h Z
        plaqueTabs||d=mod(w,h,0)/20|| M 0 0 L d 0 A d d 0 90d Z M 0 h-d A d d 270d 90d L 0 h Z M w 0 L w d A d d 90d 90d Z M w-d h A d d 180d 90d L w h Z
        chartPlus|||| nostroke M 0 0 L w 0 L w h L 0 h Z | nofill M hc 0 L hc h M 0 vc L w vc
        chartX|||| nostroke M 0 0 L w 0 L w h L 0 h Z | nofill M 0 0 L w h M w 0 L 0 h
        chartStar|||| nostroke M 0 0 L w 0 L w h L 0 h Z | nofill M 0 0 L w h M w 0 L 0 h M hc 0 L hc h
        """;

    private static readonly Lazy<Dictionary<string, string>> Lines = new(() =>
        AllShapes.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToDictionary(l => l[..l.IndexOf('|', StringComparison.Ordinal)], StringComparer.OrdinalIgnoreCase));

    public static IEnumerable<string> Names => Lines.Value.Keys;

    public static bool Has(string name) => Lines.Value.ContainsKey(name);

    /// <summary>The usual values of a shape, in order.</summary>
    public static IReadOnlyList<(string Name, double Value)> Usual(string name) =>
        Parts(name) is not { } parts ? [] : parts[1].StartsWith('=') ? Usual(parts[1][1..].Split(' ')[0]) : [.. Pairs(parts[1], ' ').Select(p => (p.Name, double.Parse(p.Value, System.Globalization.CultureInfo.InvariantCulture)))];

    /// <summary>Null for an unknown name.</summary>
    public static Form? Make(string name, IReadOnlyDictionary<string, double>? adjust, float width, float height)
    {
        if (Parts(name) is not { } parts)
        {
            return null;
        }

        if (parts[1].StartsWith('='))
        {
            var words = parts[1][1..].Split(' ');
            var turned = words.Contains("turned");
            var other = Make(words[0], adjust, turned ? height : width, turned ? width : height);
            return other?.Moved(turned, words.Contains("flipx"), words.Contains("flipy"), width, height);
        }

        var sums = new Sums(width, height);
        foreach (var (key, value) in Pairs(parts[1], ' '))
        {
            sums[key] = adjust is not null && adjust.TryGetValue(key, out var own) ? own : sums.Work(value);
        }

        foreach (var (key, value) in Pairs(parts[2], ';'))
        {
            sums[key] = sums.Work(value);
        }

        var corners = parts[3].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var text = corners.Length == 4
            ? new SkiaSharp.SKRect((float)sums.Work(corners[0]), (float)sums.Work(corners[1]), (float)sums.Work(corners[2]), (float)sums.Work(corners[3]))
            : new SkiaSharp.SKRect(0, 0, width, height);
        return new Form([.. parts[4..].Select(p => PathWords.Read(p, sums))], text);
    }

    private static string[]? Parts(string name) => Lines.Value.TryGetValue(name, out var line) ? line.Split('|') : null;

    private static IEnumerable<(string Name, string Value)> Pairs(string text, char between) => text
        .Split(between, StringSplitOptions.RemoveEmptyEntries)
        .Select(p => p.Split('=', 2))
        .Select(p => (p[0], p[1]));
}
